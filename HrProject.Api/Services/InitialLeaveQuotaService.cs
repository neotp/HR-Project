using Npgsql;

namespace HrProject.Api.Services;

public static class InitialLeaveQuotaService
{
    public static async Task CreateForNewEmployee(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string employeeCode,
        DateOnly startDate,
        string actionBy,
        string actionByName,
        CancellationToken cancellationToken,
        string source = "PRE_EMPLOYEE_CONVERSION")
    {
        var quotaYear = startDate == default
            ? TimeZoneInfo.ConvertTimeBySystemTimeZoneId(
                DateTimeOffset.UtcNow,
                OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Bangkok").Year
            : startDate.Year;

        const string sql = """
            WITH inserted_quotas AS
            (
                INSERT INTO public.leave_quotas
                    (employee_id, leave_type_id, quota_year, quota_hours, used_hours,
                     notes, created_by, created_by_name, updated_by, updated_by_name,
                     quota_status, new_entitlement_hours, carried_forward_hours,
                     annual_excess_hours, finalized_at)
                SELECT @employee_code, leave_type.id, @quota_year,
                       entitlement.hours,
                       0,
                       CASE WHEN leave_type.code = 'VACATION' AND entitlement.hours = 0
                            THEN 'Initial PGS vacation entitlement: 0 hours'
                            WHEN leave_type.code = 'VACATION'
                            THEN 'Initial vacation entitlement: 3 days'
                            ELSE 'Initial quota from leave type master' END,
                       @action_by, @action_by_name, @action_by, @action_by_name,
                       'FINALIZED',
                       entitlement.hours,
                       0, 0, CURRENT_TIMESTAMP
                FROM public.employees employee
                CROSS JOIN public.leave_types leave_type
                LEFT JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
                LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
                CROSS JOIN LATERAL (
                    SELECT CASE WHEN leave_type.code <> 'VACATION' THEN leave_type.default_hours
                                WHEN public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name)
                                THEN 0 ELSE 24 END AS hours
                ) entitlement
                WHERE employee.employee_code = @employee_code
                  AND leave_type.is_active = TRUE
                  AND (leave_type.code NOT IN ('UNPAID', 'PATERNITY', 'ORDINATION')
                       OR (leave_type.code = 'UNPAID' AND lower(regexp_replace(coalesce(basic.title, ''), '[.[:space:]]', '', 'g'))
                           IN ('นาง', 'นางสาว', 'นส', 'mrs', 'ms', 'miss'))
                       OR (leave_type.code IN ('PATERNITY', 'ORDINATION') AND lower(regexp_replace(coalesce(basic.title, ''), '[.[:space:]]', '', 'g'))
                           IN ('นาย', 'mr')))
                ON CONFLICT (employee_id, leave_type_id, quota_year) DO NOTHING
                RETURNING id, quota_hours, notes
            )
            INSERT INTO public.leave_quota_history
                (leave_quota_id, action, details_text, before_data, after_data,
                 action_by, action_by_name)
            SELECT inserted.id, 'CREATE', inserted.notes, NULL,
                   jsonb_build_object(
                       'quotaHours', inserted.quota_hours,
                       'quotaYear', @quota_year,
                       'source', @source),
                   @action_by, @action_by_name
            FROM inserted_quotas inserted
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("employee_code", employeeCode);
        command.Parameters.AddWithValue("quota_year", quotaYear);
        command.Parameters.AddWithValue("action_by", actionBy);
        command.Parameters.AddWithValue("action_by_name", actionByName);
        command.Parameters.AddWithValue("source", source);
        await command.ExecuteNonQueryAsync(cancellationToken);

        await using var creditCommand = new NpgsqlCommand("""
            SELECT public.post_pgs_holiday_leave_credits(
                (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Bangkok')::DATE, @employee_code)
            """, connection, transaction);
        creditCommand.Parameters.AddWithValue("employee_code", employeeCode);
        await creditCommand.ExecuteNonQueryAsync(cancellationToken);
    }
}
