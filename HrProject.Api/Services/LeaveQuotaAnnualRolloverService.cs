using Npgsql;

namespace HrProject.Api.Services;

public sealed class LeaveQuotaAnnualRolloverService(NpgsqlDataSource dataSource)
{
    private const string EntitlementCandidatesSql = """
        SELECT employee.employee_code AS employee_id,
               leave_type.id AS leave_type_id,
               leave_type.code AS leave_type_code,
               CASE WHEN leave_type.code = 'VACATION'
                    THEN public.calculate_vacation_entitlement_hours(employee.employee_code, @quota_year)
                    ELSE leave_type.default_hours END AS new_entitlement_hours,
               CASE WHEN leave_type.code = 'VACATION' AND EXTRACT(YEAR FROM company.start_date)::INT + 1 = @quota_year
                    THEN (company.start_date + INTERVAL '1 year')::DATE END AS anniversary_due_on,
               public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name) AS is_pgs
        FROM public.employees employee
        JOIN public.employee_company_info company ON company.employee_id = employee.id
        LEFT JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
        CROSS JOIN public.leave_types leave_type
        WHERE employee.is_active = TRUE
          AND leave_type.is_active = TRUE
          AND (leave_type.code NOT IN ('UNPAID', 'PATERNITY', 'ORDINATION')
               OR (leave_type.code = 'UNPAID' AND lower(regexp_replace(coalesce(basic.title, ''), '[.[:space:]]', '', 'g'))
                   IN ('นาง', 'นางสาว', 'นส', 'mrs', 'ms', 'miss'))
               OR (leave_type.code IN ('PATERNITY', 'ORDINATION') AND lower(regexp_replace(coalesce(basic.title, ''), '[.[:space:]]', '', 'g'))
                   IN ('นาย', 'mr')))
          AND company.start_date IS NOT NULL
          AND company.start_date <= make_date(@quota_year, 12, 31)
        """;

    public async Task<int> CreateProjectedQuotasAsync(int quotaYear, CancellationToken cancellationToken)
    {
        if (quotaYear is < 2000 or > 2200)
            throw new ArgumentOutOfRangeException(nameof(quotaYear));

        const string sql = $"""
            WITH candidates AS (
                {EntitlementCandidatesSql}
            )
            INSERT INTO public.leave_quotas
                (employee_id, leave_type_id, quota_year, quota_hours, used_hours, notes,
                 created_by, created_by_name, updated_by, updated_by_name,
                 quota_status, new_entitlement_hours, carried_forward_hours, annual_excess_hours,
                 anniversary_due_on, anniversary_grant_hours)
            SELECT candidate.employee_id, candidate.leave_type_id, @quota_year,
                   CASE WHEN candidate.is_pgs AND candidate.anniversary_due_on IS NOT NULL
                        THEN 0 ELSE candidate.new_entitlement_hours END, 0, @notes,
                   'SYSTEM', @system_name, 'SYSTEM', @system_name,
                   'PROJECTED', candidate.new_entitlement_hours, 0, 0,
                   CASE WHEN candidate.is_pgs THEN candidate.anniversary_due_on END,
                   CASE WHEN candidate.is_pgs AND candidate.anniversary_due_on IS NOT NULL
                        THEN candidate.new_entitlement_hours ELSE 72 END
            FROM candidates candidate
            WHERE NOT EXISTS (
                SELECT 1 FROM public.leave_quotas existing
                WHERE existing.employee_id = candidate.employee_id
                  AND existing.leave_type_id = candidate.leave_type_id
                  AND existing.quota_year = @quota_year
            )
            ON CONFLICT (employee_id, leave_type_id, quota_year) DO NOTHING
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = 300;
        command.Parameters.AddWithValue("quota_year", quotaYear);
        command.Parameters.AddWithValue("notes", $"Projected new leave entitlement for {quotaYear}");
        command.Parameters.AddWithValue("system_name", "Annual leave quota system");
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> ProcessAsync(int quotaYear, CancellationToken cancellationToken, bool pgsOnly = false)
    {
        if (quotaYear is < 2000 or > 2200)
            throw new ArgumentOutOfRangeException(nameof(quotaYear));

        const string sql = $"""
            WITH annual_lock AS
            (
                SELECT pg_advisory_xact_lock(hashtextextended('LEAVE_QUOTA_ANNUAL:' || @quota_year, 0))
            ),
            entitlement_candidates AS
            (
                {EntitlementCandidatesSql}
            ),
            candidates AS
            (
                SELECT eligible.*,
                       GREATEST(COALESCE(previous_quota.quota_hours, 0)
                           - COALESCE(previous_usage.used_hours, 0), 0) AS previous_remaining_hours,
                       COALESCE(future_carry_usage.reserved_hours, 0) AS future_carry_reserved_hours,
                       COALESCE(approved_extra.hours, 0) AS approved_extra_hours,
                       COALESCE(holiday_credit.hours, 0) AS holiday_credit_hours,
                       CASE WHEN eligible.is_pgs THEN 48 ELSE 96 END AS opening_cap_hours
                FROM entitlement_candidates eligible
                CROSS JOIN annual_lock
                LEFT JOIN public.leave_quotas previous_quota
                  ON previous_quota.employee_id = eligible.employee_id
                 AND previous_quota.leave_type_id = eligible.leave_type_id
                 AND previous_quota.quota_year = @quota_year - 1
                LEFT JOIN public.leave_quotas existing_quota
                  ON existing_quota.employee_id = eligible.employee_id
                 AND existing_quota.leave_type_id = eligible.leave_type_id
                 AND existing_quota.quota_year = @quota_year
                LEFT JOIN LATERAL
                (
                    SELECT SUM((h.after_data->>'creditedHours')::NUMERIC) AS hours
                    FROM public.leave_quota_history h
                    WHERE h.leave_quota_id = existing_quota.id
                      AND h.after_data ? 'creditedHours'
                ) approved_extra ON eligible.leave_type_code = 'VACATION'
                LEFT JOIN LATERAL
                (
                    SELECT SUM(credit.hours) AS hours
                    FROM public.pgs_holiday_leave_credits credit
                    WHERE credit.leave_quota_id = existing_quota.id
                ) holiday_credit ON TRUE
                LEFT JOIN LATERAL
                (
                    SELECT COALESCE(SUM(allocation.allocated_hours), 0) AS used_hours
                    FROM public.leave_quota_effective_allocations allocation
                    WHERE allocation.employee_id = eligible.employee_id
                      AND allocation.leave_type_id = eligible.leave_type_id
                      AND allocation.source_quota_year = @quota_year - 1
                      AND allocation.released_at IS NULL
                ) previous_usage ON TRUE
                LEFT JOIN LATERAL
                (
                    SELECT COALESCE(SUM(allocation.allocated_hours), 0) AS reserved_hours
                    FROM public.leave_quota_effective_allocations allocation
                    WHERE allocation.employee_id = eligible.employee_id
                      AND allocation.leave_type_id = eligible.leave_type_id
                      AND allocation.source_quota_year = @quota_year - 1
                      AND allocation.leave_year = @quota_year
                      AND allocation.allocation_type = 'PRIOR_YEAR_BALANCE'
                      AND allocation.released_at IS NULL
                ) future_carry_usage ON TRUE
                WHERE NOT @pgs_only OR (eligible.is_pgs AND eligible.leave_type_code = 'VACATION'
                    AND public.pgs_vacation_policy_start() < make_date(@quota_year, 1, 1))
            ),
            calculated AS
            (
                SELECT *,
                       CASE WHEN leave_type_code = 'VACATION'
                            THEN LEAST(opening_cap_hours, previous_remaining_hours + future_carry_reserved_hours
                                 + new_entitlement_hours)
                            ELSE new_entitlement_hours END AS opening_quota_hours,
                       CASE WHEN leave_type_code = 'VACATION'
                            THEN GREATEST(previous_remaining_hours + future_carry_reserved_hours
                                 + new_entitlement_hours - opening_cap_hours, 0)
                            ELSE 0 END AS annual_excess_hours,
                       CASE WHEN leave_type_code = 'VACATION'
                            THEN LEAST(previous_remaining_hours + future_carry_reserved_hours,
                                 GREATEST(opening_cap_hours - new_entitlement_hours, 0))
                            ELSE 0 END AS carried_forward_hours
                FROM candidates
            ),
            inserted_rollovers AS
            (
                INSERT INTO public.leave_quota_yearly_rollovers
                    (employee_id, leave_type_id, quota_year, previous_remaining_hours,
                     new_default_hours, opening_quota_hours, annual_excess_hours)
                SELECT employee_id, leave_type_id, @quota_year, previous_remaining_hours,
                       new_entitlement_hours, opening_quota_hours, annual_excess_hours
                FROM calculated
                ON CONFLICT (employee_id, leave_type_id, quota_year) DO NOTHING
                RETURNING employee_id, leave_type_id
            ),
            rows_to_finalize AS
            (
                SELECT calculated.*
                FROM calculated
                JOIN inserted_rollovers USING (employee_id, leave_type_id)
            ),
            upserted_quotas AS
            (
                INSERT INTO public.leave_quotas
                    (employee_id, leave_type_id, quota_year, quota_hours, notes,
                     created_by, created_by_name, updated_by, updated_by_name,
                     quota_status, new_entitlement_hours, carried_forward_hours,
                     annual_excess_hours, finalized_at, anniversary_due_on, anniversary_grant_hours)
                SELECT employee_id, leave_type_id, @quota_year, opening_quota_hours + approved_extra_hours + holiday_credit_hours
                       - CASE WHEN anniversary_due_on IS NOT NULL THEN new_entitlement_hours ELSE 0 END,
                       @notes, 'SYSTEM', @system_name, 'SYSTEM', @system_name,
                       'FINALIZED', new_entitlement_hours, carried_forward_hours,
                       annual_excess_hours, CURRENT_TIMESTAMP, anniversary_due_on,
                       CASE WHEN anniversary_due_on IS NOT NULL THEN new_entitlement_hours ELSE 72 END
                FROM rows_to_finalize
                ON CONFLICT (employee_id, leave_type_id, quota_year)
                DO UPDATE SET
                    quota_hours = EXCLUDED.quota_hours,
                    notes = EXCLUDED.notes,
                    updated_by = EXCLUDED.updated_by,
                    updated_by_name = EXCLUDED.updated_by_name,
                    quota_status = 'FINALIZED',
                    new_entitlement_hours = EXCLUDED.new_entitlement_hours,
                    carried_forward_hours = EXCLUDED.carried_forward_hours,
                    annual_excess_hours = EXCLUDED.annual_excess_hours,
                    finalized_at = CURRENT_TIMESTAMP,
                    anniversary_due_on = EXCLUDED.anniversary_due_on,
                    anniversary_grant_hours = EXCLUDED.anniversary_grant_hours,
                    anniversary_posted_at = NULL
                RETURNING id
            )
            SELECT COUNT(*)::INT FROM inserted_rollovers
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.CommandTimeout = 300;
        command.Parameters.AddWithValue("quota_year", quotaYear);
        command.Parameters.AddWithValue("pgs_only", pgsOnly);
        command.Parameters.AddWithValue("notes", $"Annual quota calculation for {quotaYear}");
        command.Parameters.AddWithValue("system_name", "Annual leave quota system");
        return (int)(await command.ExecuteScalarAsync(cancellationToken) ?? 0);
    }

    public async Task PostPgsHolidayCreditsAsync(DateOnly throughDate, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT public.post_pgs_holiday_leave_credits(@through)");
        command.CommandTimeout = 300;
        command.Parameters.AddWithValue("through", throughDate);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Earlier imported anniversaries need a separate reconciliation of the legacy balance.
    private static readonly DateOnly AnniversaryCutover = new(2026, 12, 3);

    public async Task<int> PostAnniversaryEntitlementsAsync(
        DateOnly today, CancellationToken cancellationToken, bool pgsOnly = false)
    {
        if (today < AnniversaryCutover) return 0;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('VACATION_FIRST_ANNIVERSARY', 0))", connection, transaction))
            await command.ExecuteNonQueryAsync(cancellationToken);

        // Keep confirmed legacy base hours. Record only the pending credit when the imported
        // snapshot predates the anniversary and the ledger shows no full grant already.
        const string scheduleImportedSql = """
            UPDATE public.leave_quotas q
            SET anniversary_due_on = (company.start_date + INTERVAL '1 year')::DATE,
                new_entitlement_hours = q.new_entitlement_hours + 72
            FROM public.employees employee
            JOIN public.employee_company_info company ON company.employee_id = employee.id
            JOIN public.leave_types leave_type ON leave_type.code = 'VACATION' AND leave_type.is_active
            WHERE q.employee_id = employee.employee_code AND employee.is_active
              AND BTRIM(company.employee_status) = 'พนักงาน'
              AND NOT public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name)
              AND q.leave_type_id = leave_type.id AND q.quota_year = @import_year
              AND (company.start_date + INTERVAL '1 year')::DATE >= @cutover
              AND EXTRACT(YEAR FROM company.start_date)::INT + 1 = q.quota_year
              AND q.notes = 'ยอดตั้งต้นจากไฟล์สรุปโควต้า'
              AND (q.created_at AT TIME ZONE 'Asia/Bangkok')::DATE < (company.start_date + INTERVAL '1 year')::DATE
              AND q.anniversary_due_on IS NULL AND q.new_entitlement_hours < 72 AND q.quota_hours < 72
              AND NOT EXISTS (
                  SELECT 1 FROM public.leave_quota_movements movement
                  WHERE movement.leave_quota_id = q.id AND movement.source_type = 'LEAVE_QUOTA'
                    AND movement.change_hours >= 72
              )
            """;
        if (!pgsOnly)
        {
            await using var command = new NpgsqlCommand(scheduleImportedSql, connection, transaction);
            command.Parameters.AddWithValue("import_year", AnniversaryCutover.Year);
            command.Parameters.AddWithValue("cutover", AnniversaryCutover);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        const string postSql = """
            WITH due AS (
                SELECT q.id, CASE WHEN EXISTS (
                    SELECT 1 FROM public.leave_quota_movements movement
                    WHERE movement.leave_quota_id = q.id AND movement.source_type = 'LEAVE_QUOTA'
                      AND movement.movement_type = 'QUOTA_ADJUSTED' AND movement.change_hours = 72
                      AND NOT public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name)
                ) THEN 0 ELSE q.anniversary_grant_hours END AS hours_to_post
                FROM public.leave_quotas q
                JOIN public.employees employee ON employee.employee_code = q.employee_id AND employee.is_active
                JOIN public.employee_company_info company ON company.employee_id = employee.id
                JOIN public.leave_types leave_type ON leave_type.id = q.leave_type_id
                    AND leave_type.code = 'VACATION' AND leave_type.is_active
                WHERE (NOT @pgs_only AND BTRIM(company.employee_status) = 'พนักงาน'
                       OR public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name))
                  AND q.anniversary_due_on BETWEEN @cutover AND @today
                  AND q.anniversary_due_on = (company.start_date + INTERVAL '1 year')::DATE
                  AND q.anniversary_posted_at IS NULL
                FOR UPDATE OF q
            ), posted AS (
                UPDATE public.leave_quotas q
                SET quota_hours = q.quota_hours + due.hours_to_post, anniversary_posted_at = CURRENT_TIMESTAMP,
                    updated_by = 'SYSTEM', updated_by_name = 'Annual leave quota system'
                FROM due WHERE q.id = due.id AND q.anniversary_posted_at IS NULL
                RETURNING q.id, q.quota_year, q.quota_hours, q.anniversary_due_on, due.hours_to_post
            )
            INSERT INTO public.leave_quota_history
                (leave_quota_id, action, details_text, before_data, after_data, action_by, action_by_name)
            SELECT id, 'UPDATE', CASE WHEN hours_to_post = 0 THEN 'ตรวจพบสิทธิ์ครบอายุงาน 1 ปีที่บันทึกไว้แล้ว'
                                     ELSE 'เพิ่มสิทธิ์ลาพักร้อนเมื่ออายุงานครบ 1 ปี' END,
                   jsonb_build_object('quotaHours', quota_hours - hours_to_post, 'quotaYear', quota_year),
                   jsonb_build_object('quotaHours', quota_hours, 'quotaYear', quota_year,
                                      'anniversaryHours', hours_to_post, 'effectiveDate', anniversary_due_on),
                   'SYSTEM', 'Annual leave quota system'
            FROM posted
            """;
        int postedCount;
        await using (var command = new NpgsqlCommand(postSql, connection, transaction))
        {
            command.Parameters.AddWithValue("cutover", AnniversaryCutover);
            command.Parameters.AddWithValue("today", today);
            command.Parameters.AddWithValue("pgs_only", pgsOnly);
            postedCount = await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return postedCount;
    }
}
