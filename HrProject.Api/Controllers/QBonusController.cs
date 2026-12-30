using System.Security.Claims;
using HrProject.Api.Services;
using HrProject.Api.Tools;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/q-bonus")]
[Authorize(Policy = "HrApiScope")]
public sealed class QBonusController(
    NpgsqlDataSource dataSource,
    PageAccessService pageAccessService,
    PageActionPermissionService actionPermissionService) : ControllerBase
{
    [HttpGet("policies")]
    public async Task<ActionResult<IReadOnlyList<QBonusPolicyDto>>> GetPolicies(CancellationToken token)
    {
        if (!await CanManageMaster(token)) return Forbid();
        const string sql = """
            SELECT id, effective_from, late_per_occurrence_percent, late_grace_minutes,
                   late_step_minutes, late_per_step_percent, absent_per_day_percent,
                   sick_with_certificate_percent
            FROM public.q_bonus_policies ORDER BY effective_from DESC
            """;
        var rows = new List<QBonusPolicyDto>();
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rows.Add(new(
            reader.GetInt64(0), reader.GetFieldValue<DateOnly>(1), reader.GetDecimal(2),
            reader.GetInt32(3), reader.GetInt32(4), reader.GetDecimal(5),
            reader.GetDecimal(6), reader.GetDecimal(7)));
        return Ok(rows);
    }

    [HttpPut("policies")]
    public async Task<ActionResult<QBonusPolicyDto>> SavePolicy(
        SaveQBonusPolicyRequest request, CancellationToken token)
    {
        if (!await CanEditMaster(token)) return Forbid();
        if (request.LateGraceMinutes < 0 || request.LateStepMinutes <= 0 ||
            new[] { request.LatePerOccurrencePercent, request.LatePerStepPercent,
                request.AbsentPerDayPercent, request.SickWithCertificatePercent }
                .Any(rate => rate is < 0 or > 100))
            return BadRequest("อัตราหรือช่วงนาทีไม่ถูกต้อง");
        const string sql = """
            INSERT INTO public.q_bonus_policies
                (effective_from, late_per_occurrence_percent, late_grace_minutes,
                 late_step_minutes, late_per_step_percent, absent_per_day_percent,
                 sick_with_certificate_percent)
            VALUES (@date,@occurrence,@grace,@step_minutes,@step_rate,@absent,@sick_certificate)
            ON CONFLICT(effective_from) DO UPDATE SET
                late_per_occurrence_percent=EXCLUDED.late_per_occurrence_percent,
                late_grace_minutes=EXCLUDED.late_grace_minutes,
                late_step_minutes=EXCLUDED.late_step_minutes,
                late_per_step_percent=EXCLUDED.late_per_step_percent,
                absent_per_day_percent=EXCLUDED.absent_per_day_percent,
                sick_with_certificate_percent=EXCLUDED.sick_with_certificate_percent,
                updated_at=CURRENT_TIMESTAMP
            RETURNING id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("date", request.EffectiveFrom);
        command.Parameters.AddWithValue("occurrence", request.LatePerOccurrencePercent);
        command.Parameters.AddWithValue("grace", request.LateGraceMinutes);
        command.Parameters.AddWithValue("step_minutes", request.LateStepMinutes);
        command.Parameters.AddWithValue("step_rate", request.LatePerStepPercent);
        command.Parameters.AddWithValue("absent", request.AbsentPerDayPercent);
        command.Parameters.AddWithValue("sick_certificate", request.SickWithCertificatePercent);
        var id = (long)(await command.ExecuteScalarAsync(token))!;
        return Ok(new QBonusPolicyDto(id, request.EffectiveFrom,
            request.LatePerOccurrencePercent, request.LateGraceMinutes,
            request.LateStepMinutes, request.LatePerStepPercent,
            request.AbsentPerDayPercent, request.SickWithCertificatePercent));
    }

    [HttpGet("waive-reasons")]
    public async Task<ActionResult<IReadOnlyList<QBonusWaiveReasonDto>>> GetWaiveReasons(
        [FromQuery] bool includeInactive = false, CancellationToken token = default)
    {
        var actor = await ResolveActor(token);
        if (actor is null) return Unauthorized();
        if (includeInactive && !await CanManageMaster(token)) return Forbid();
        const string sql = """
            SELECT id, code, name_th, applicable_leave_type_code,
                   waive_percent_per_day, display_order, is_active
            FROM public.q_bonus_waive_reasons
            WHERE (@include_inactive OR is_active)
            ORDER BY display_order, id
            """;
        var rows = new List<QBonusWaiveReasonDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("include_inactive", includeInactive);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token)) rows.Add(new(
            reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.GetDecimal(4), reader.GetInt32(5),
            reader.GetBoolean(6)));
        return Ok(rows);
    }

    [HttpPut("waive-reasons/{id:long}")]
    public async Task<ActionResult<QBonusWaiveReasonDto>> SaveWaiveReason(
        long id, SaveQBonusWaiveReasonRequest request, CancellationToken token)
    {
        if (!await CanEditMaster(token)) return Forbid();
        if (string.IsNullOrWhiteSpace(request.NameTh) ||
            request.WaivePercentPerDay is < 0 or > 100 ||
            request.ApplicableLeaveTypeCode != "PERSONAL")
            return BadRequest("เหตุผล Waive ใช้ได้เฉพาะลากิจไม่รับเงินเดือนและอัตรา 0–100%");
        const string sql = """
            UPDATE public.q_bonus_waive_reasons SET
                name_th=@name, waive_percent_per_day=@rate,
                display_order=@sort_order, is_active=@active, updated_at=CURRENT_TIMESTAMP
            WHERE id=@id RETURNING code
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("name", request.NameTh.Trim());
        command.Parameters.AddWithValue("rate", request.WaivePercentPerDay);
        command.Parameters.AddWithValue("sort_order", request.DisplayOrder);
        command.Parameters.AddWithValue("active", request.IsActive);
        var code = await command.ExecuteScalarAsync(token) as string;
        return code is null ? NotFound() : Ok(new QBonusWaiveReasonDto(
            id, code, request.NameTh.Trim(), "PERSONAL", request.WaivePercentPerDay,
            request.DisplayOrder, request.IsActive));
    }

    [HttpGet("my")]
    public async Task<ActionResult<IReadOnlyList<QBonusResultDto>>> GetMy(
        [FromQuery] int? year, [FromQuery] int? quarter, CancellationToken token)
    {
        var actor = await ResolveActor(token);
        if (actor is null) return Unauthorized();
        var bangkokNow = DateTime.UtcNow.AddHours(7);
        year ??= bangkokNow.Year;
        quarter ??= (bangkokNow.Month - 1) / 3 + 1;
        if (!ValidPeriod(year.Value, quarter.Value)) return BadRequest("ปีหรือไตรมาสไม่ถูกต้อง");
        var results = await ReadResults(actor, year, quarter, token);
        if (results.Count == 0)
        {
            const string employeeSql = """
                SELECT COALESCE(NULLIF(b.full_name_th,''), NULLIF(b.full_name_en,''), e.employee_code),
                       COALESCE(c.department,'')
                FROM public.employees e
                LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
                LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
                WHERE e.employee_code=@code
                LIMIT 1
                """;
            var name = actor;
            var department = string.Empty;
            await using var command = dataSource.CreateCommand(employeeSql);
            command.Parameters.AddWithValue("code", actor);
            await using var reader = await command.ExecuteReaderAsync(token);
            if (await reader.ReadAsync(token))
            {
                name = reader.GetString(0);
                department = reader.GetString(1);
            }

            var periodStart = new DateOnly(year.Value, (quarter.Value - 1) * 3 + 1, 1);
            var periodEnd = periodStart.AddMonths(3).AddDays(-1);
            results.Add(new QBonusResultDto(0, actor, name, department,
                year.Value, quarter.Value, periodStart, periodEnd,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                "NO_DATA", DateTimeOffset.UtcNow, []));
        }
        return Ok(results);
    }

    [HttpGet("manage")]
    public async Task<ActionResult<IReadOnlyList<QBonusResultDto>>> GetManaged(
        [FromQuery] int year, [FromQuery] int quarter, CancellationToken token)
    {
        var scope = await GetManagementScope(token);
        if (!scope.CanAccess) return Forbid();
        if (!ValidPeriod(year, quarter)) return BadRequest("ปีหรือไตรมาสไม่ถูกต้อง");
        return Ok(await ReadResults(null, year, quarter, token, scope.SupervisorId));
    }

    [HttpGet("export")]
    public async Task<IActionResult> Export(
        [FromQuery] int year, [FromQuery] int quarter, CancellationToken token)
    {
        var scope = await GetManagementScope(token);
        if (!scope.CanAccess) return Forbid();
        if (!ValidPeriod(year, quarter)) return BadRequest("ปีหรือไตรมาสไม่ถูกต้อง");
        var rows = await ReadResults(null, year, quarter, token, scope.SupervisorId);
        var content = QBonusWorkbookWriter.Write(rows, year, quarter);
        return File(content,
            "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            $"Q_Bonus_Q{quarter}_{year}.xlsx");
    }

    [HttpGet("payroll-deduction-summary")]
    public async Task<ActionResult<IReadOnlyList<PayrollDeductionSummaryRow>>> GetPayrollDeductionSummary(
        [FromQuery] int year, [FromQuery] DateOnly? startDate, [FromQuery] DateOnly? endDate,
        CancellationToken token)
    {
        var actor = await ResolveActor(token);
        if (actor is null || !await pageAccessService.HasAccess(actor, "PAYROLL_DEDUCTION_SUMMARY", token))
            return Forbid();
        if (!ValidPeriod(year, 1) || startDate > endDate)
            return BadRequest("ปีหรือช่วงวันที่ไม่ถูกต้อง");

        var firstDay = new DateOnly(year, 1, 1);
        var lastDay = new DateOnly(year, 12, 31);
        var from = startDate > firstDay ? startDate.Value : firstDay;
        var to = endDate < lastDay ? endDate.Value : lastDay;
        if (from > to) return Ok(Array.Empty<PayrollDeductionSummaryRow>());

        const string sql = """
            WITH activity AS (
                SELECT a.employee_id, COUNT(*)::int AS absent_days, SUM(a.missing_minutes) AS absent_minutes,
                       0 AS unpaid_days, 0::numeric AS unpaid_hours
                FROM public.attendance_daily_records a
                WHERE a.work_date BETWEEN @from_date AND @to_date
                  AND a.final_status IN ('PRESENT', 'LATE', 'ABSENT') AND a.missing_minutes > 0
                GROUP BY a.employee_id
                UNION ALL
                SELECT d.creator_employee_id, 0, 0::bigint,
                       COUNT(DISTINCT d.leave_date)::int, SUM(d.leave_hours)
                FROM public.leave_documents d
                JOIN public.leave_types t ON t.id = d.leave_type_id AND t.code = 'PERSONAL'
                WHERE d.leave_date BETWEEN @from_date AND @to_date AND d.status IN ('APPROVED', 'CANCEL_REQUESTED')
                  AND d.leave_hours > 0
                GROUP BY d.creator_employee_id
            ), totals AS (
                SELECT employee_id, SUM(absent_days)::int AS absent_days, SUM(absent_minutes)::bigint AS absent_minutes,
                       SUM(unpaid_days)::int AS unpaid_days, SUM(unpaid_hours) AS unpaid_hours
                FROM activity
                GROUP BY employee_id
            )
            SELECT t.employee_id,
                   COALESCE(NULLIF(BTRIM(b.full_name_th), ''), NULLIF(BTRIM(b.full_name_en), ''), t.employee_id),
                   COALESCE(NULLIF(BTRIM(b.full_name_en), ''),
                            CONCAT_WS(' ', NULLIF(BTRIM(b.first_name_en), ''), NULLIF(BTRIM(b.last_name_en), ''))),
                   COALESCE(c.department, ''), t.absent_days, t.absent_minutes, t.unpaid_days, t.unpaid_hours,
                   COALESCE(NULLIF(BTRIM(supervisor.full_name_en), ''),
                            NULLIF(CONCAT_WS(' ', NULLIF(BTRIM(supervisor.first_name_en), ''),
                                                 NULLIF(BTRIM(supervisor.last_name_en), '')), ''),
                            CASE WHEN c.supervisor_name ~ '[A-Za-z]' AND c.supervisor_name !~ '[ก-๙]'
                                 THEN BTRIM(c.supervisor_name) END)
            FROM totals t
            LEFT JOIN public.employees e ON e.employee_code = t.employee_id
            LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
            LEFT JOIN public.employee_company_info c ON c.employee_id = e.id
            LEFT JOIN public.employees manager ON manager.employee_code = NULLIF(BTRIM(c.supervisor_employee_id), '')
            LEFT JOIN public.employee_basic_info supervisor ON supervisor.employee_id = manager.id
            ORDER BY t.employee_id
            """;
        var rows = new List<PayrollDeductionSummaryRow>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("from_date", from);
        command.Parameters.AddWithValue("to_date", to);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            rows.Add(new PayrollDeductionSummaryRow(
                reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetInt64(5), reader.GetInt32(6), reader.GetDecimal(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        return Ok(rows);
    }

    private async Task<List<QBonusResultDto>> ReadResults(
        string? employeeId, int? year, int? quarter, CancellationToken token, string? supervisorId = null)
    {
        const string sql = $"""
            SELECT result.id, result.employee_id, result.employee_name, result.department, result.bonus_year, result.bonus_quarter,
                   result.period_start, result.period_end, result.late_occurrences, result.late_minutes,
                   result.late_occurrence_percent, result.late_minutes_percent, result.late_percent,
                   result.absent_minutes, result.gross_percent, result.waived_percent, result.net_percent,
                   result.status, result.calculated_at, result.missing_source_days,
                   COALESCE(NULLIF(BTRIM(basic.full_name_en), ''),
                            CONCAT_WS(' ', NULLIF(BTRIM(basic.first_name_en), ''), NULLIF(BTRIM(basic.last_name_en), '')))
            FROM public.q_bonus_results result
            LEFT JOIN public.employees employee ON employee.employee_code=result.employee_id
            LEFT JOIN public.employee_basic_info basic ON basic.employee_id=employee.id
            WHERE (@employee_id::text IS NULL OR result.employee_id=@employee_id)
              AND (@supervisor_id::text IS NULL OR result.employee_id IN ({PageAccessService.QBonusTeamMembersSql}))
              AND (@year::int IS NULL OR result.bonus_year=@year)
              AND (@quarter::int IS NULL OR result.bonus_quarter=@quarter)
            ORDER BY result.bonus_year DESC, result.bonus_quarter DESC, result.employee_id
            """;
        var heads = new List<QBonusResultDto>();
        await using (var command = dataSource.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("employee_id", (object?)employeeId ?? DBNull.Value);
            command.Parameters.AddWithValue("supervisor_id", (object?)supervisorId ?? DBNull.Value);
            command.Parameters.AddWithValue("year", (object?)year ?? DBNull.Value);
            command.Parameters.AddWithValue("quarter", (object?)quarter ?? DBNull.Value);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) heads.Add(new(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetFieldValue<DateOnly>(6),
                reader.GetFieldValue<DateOnly>(7), reader.GetInt32(8), reader.GetInt32(9),
                reader.GetDecimal(10), reader.GetDecimal(11), reader.GetDecimal(12),
                reader.GetInt32(13), reader.GetDecimal(14), reader.GetDecimal(15),
                reader.GetDecimal(16), reader.GetInt32(19), reader.GetString(17),
                reader.GetFieldValue<DateTimeOffset>(18), []) { EmployeeEnglishName = reader.GetString(20) });
        }
        if (heads.Count == 0) return heads;
        const string detailSql = """
            SELECT id, result_id, category, source_id, source_date, description,
                   quantity, unit, rate_percent, gross_percent, waived_percent, net_percent
            FROM public.q_bonus_result_items WHERE result_id=ANY(@ids)
            ORDER BY source_date NULLS FIRST, id
            """;
        var items = heads.ToDictionary(row => row.Id, _ => new List<QBonusResultItemDto>());
        await using (var command = dataSource.CreateCommand(detailSql))
        {
            command.Parameters.AddWithValue("ids", heads.Select(row => row.Id).ToArray());
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token)) items[reader.GetInt64(1)].Add(new(
                reader.GetInt64(0), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4),
                reader.GetString(5), reader.GetDecimal(6), reader.GetString(7),
                reader.GetDecimal(8), reader.GetDecimal(9), reader.GetDecimal(10),
                reader.GetDecimal(11)));
        }
        return heads.Select(row => row with { Items = items[row.Id] }).ToList();
    }

    private static bool ValidPeriod(int year, int quarter) => year is >= 2020 and <= 2100 && quarter is >= 1 and <= 4;

    private async Task<(bool CanAccess, string? SupervisorId)> GetManagementScope(CancellationToken token)
    {
        var actor = await ResolveActor(token);
        if (actor is null) return (false, null);

        var access = await pageAccessService.GetAccess(actor, "Q_BONUS_MANAGE", token);
        return (access.CanAccess, access.GrantedByExplicitPermission ? null : actor);
    }

    private async Task<bool> CanManageMaster(CancellationToken token)
    {
        var actor = await ResolveActor(token);
        return actor is not null && await pageAccessService.HasAccess(actor, "SYSTEM_MASTER_DATA", token);
    }

    private async Task<bool> CanEditMaster(CancellationToken token)
    {
        var actor = await ResolveActor(token);
        return actor is not null &&
               await pageAccessService.HasAccess(actor, "SYSTEM_MASTER_DATA", token) &&
               await actionPermissionService.HasPermission(actor, "SYSTEM_MASTER_DATA", "EDIT", token);
    }

    private async Task<string?> ResolveActor(CancellationToken token)
    {
        var direct = User.FindFirstValue("employee_id");
        if (!string.IsNullOrWhiteSpace(direct)) return direct;
        var tenantId = User.FindFirstValue("tid");
        var objectId = User.FindFirstValue("oid");
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId)) return null;
        await using var command = dataSource.CreateCommand("""
            SELECT employee_id FROM public.microsoft_accounts
            WHERE tenant_id=@tenant_id AND entra_object_id=@object_id
              AND is_active=TRUE AND employee_id IS NOT NULL LIMIT 1
            """);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        command.Parameters.AddWithValue("object_id", objectId);
        return await command.ExecuteScalarAsync(token) as string;
    }
}
