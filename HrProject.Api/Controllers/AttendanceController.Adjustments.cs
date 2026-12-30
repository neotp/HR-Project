using HrProject.Shared.Models;
using HrProject.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class AttendanceController
{
    private const string AdjustTeamAttendance = "ADJUST_ATTENDANCE";
    private const string AdjustAllAttendance = "ADJUST_ATTENDANCE_ALL";

    private const string AttendanceAdjustmentScope = """
        daily.employee_id <> @adjustment_actor
        AND (@adjustment_all OR (
            @adjustment_team AND COALESCE(BTRIM(company.supervisor_employee_id), '') = @adjustment_actor
        ))
        """;

    private const string CanAdjustDailyResult = """
        schedule.is_work_day
        AND NOT COALESCE(company.exclude_attendance_calculation, FALSE)
        AND NOT EXISTS (
            SELECT 1 FROM public.local_pgs_sales_promoter_employees excluded
            WHERE excluded.employee_id = employee.employee_code
        )
        AND (
            (daily.final_status IN ('LATE', 'ABSENT') AND (daily.late_minutes > 0 OR daily.missing_minutes > 0))
            OR daily.time_adjusted_at IS NOT NULL
            OR daily.adjusted_late_minutes IS NOT NULL
            OR daily.adjusted_missing_minutes IS NOT NULL
        )
        AND (CURRENT_TIMESTAMP AT TIME ZONE 'Asia/Bangkok') >= daily.work_date + schedule.work_end
        AND (daily.calculated_at AT TIME ZONE 'Asia/Bangkok') >= daily.work_date + schedule.work_end
        """;

    private const string AttendanceAdjustmentEligibility =
        $"({AttendanceAdjustmentScope}) AND COALESCE(({CanAdjustDailyResult}), FALSE)";

    [HttpPost("reviews/daily/{dailyId:long}/adjustment")]
    public async Task<IActionResult> AdjustDailyAttendance(
        long dailyId, AdjustAttendanceRequest request, CancellationToken cancellationToken)
    {
        var issueTypes = NormalizeIssueTypes(request.IssueTypes);
        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > 2000)
            return BadRequest("กรุณาระบุเหตุผลการปรับสถานะไม่เกิน 2,000 ตัวอักษร");
        var adjustsTime = request.StartTime.HasValue || request.EndTime.HasValue;
        var adjustsMinutes = request.LateMinutes.HasValue || request.MissingMinutes.HasValue;
        if (adjustsTime && (request.StartTime is null || request.EndTime is null || request.StartTime >= request.EndTime))
            return BadRequest("กรุณาระบุเวลาเข้าและเวลาออก โดยเวลาออกต้องอยู่หลังเวลาเข้าในวันเดียวกัน");
        if ((adjustsTime && adjustsMinutes) || ((adjustsTime || adjustsMinutes) && request.IssueTypes?.Count > 0))
            return BadRequest("กรุณาเลือกวิธีปรับสถานะเพียงวิธีเดียว");
        if (request.LateMinutes is < 0 or > AdjustAttendanceRequest.MaxMinutesPerDay ||
            request.MissingMinutes is < 0 or > AdjustAttendanceRequest.MaxMinutesPerDay)
            return BadRequest("กรุณาระบุนาทีมาสายและนาทีขาดงานเป็นจำนวนเต็มระหว่าง 0 ถึง 1,440");
        if (!adjustsTime && !adjustsMinutes && (issueTypes.Count == 0 || issueTypes.Count != request.IssueTypes?.Count))
            return BadRequest("กรุณาเลือกมาสายหรือขาดงานที่ต้องการยก");

        var actor = await GetAuthenticatedEmployee(cancellationToken);
        if (actor is null) return Unauthorized();
        if (!await pageAccessService.HasAccess(actor.Value.EmployeeId, "ATTENDANCE_REVIEWS", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ปรับสถานะการมาทำงาน");

        var allowedActions = await actionPermissionService.GetAllowedActions(
            actor.Value.EmployeeId, "ATTENDANCE_REVIEWS", cancellationToken);
        if (!allowedActions.Contains(AdjustTeamAttendance) && !allowedActions.Contains(AdjustAllAttendance))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ปรับสถานะการมาทำงาน");

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string lockSql = $"""
            SELECT daily.final_status, daily.late_minutes, daily.missing_minutes,
                   ({AttendanceAdjustmentScope}), COALESCE(({CanAdjustDailyResult}), FALSE),
                   COALESCE(daily.adjusted_start_time, daily.first_scan_at::time),
                   COALESCE(daily.adjusted_end_time, daily.last_scan_at::time),
                   daily.employee_id, daily.work_date,
                   (daily.adjusted_late_minutes IS NOT NULL OR daily.adjusted_missing_minutes IS NOT NULL)
            FROM public.attendance_daily_records daily
            JOIN public.employees employee
              ON employee.employee_code = daily.employee_id AND employee.is_active = TRUE
            LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
            CROSS JOIN LATERAL public.get_employee_work_schedule(daily.employee_id, daily.work_date) schedule
            WHERE daily.id = @daily_id
            FOR UPDATE OF daily
            """;
        string statusBefore;
        int lateBefore;
        int missingBefore;
        TimeOnly? startBefore;
        TimeOnly? endBefore;
        string employeeId;
        DateOnly workDate;
        bool hasMinuteAdjustment;
        await using (var command = new NpgsqlCommand(lockSql, connection, transaction))
        {
            command.Parameters.AddWithValue("daily_id", dailyId);
            AddAttendanceAdjustmentScope(command, actor.Value.EmployeeId, allowedActions);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return NotFound();
            if (!reader.GetBoolean(3))
                return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ปรับสถานะของพนักงานรายนี้");
            if (!reader.GetBoolean(4))
                return Conflict("รายการนี้ไม่มีสถานะที่ปรับได้หรือยังรอผลคำนวณหลังจบวัน กรุณาโหลดรายการใหม่");
            statusBefore = reader.GetString(0);
            lateBefore = reader.GetInt32(1);
            missingBefore = reader.GetInt32(2);
            startBefore = reader.IsDBNull(5) ? null : reader.GetFieldValue<TimeOnly>(5);
            endBefore = reader.IsDBNull(6) ? null : reader.GetFieldValue<TimeOnly>(6);
            employeeId = reader.GetString(7);
            workDate = reader.GetFieldValue<DateOnly>(8);
            hasMinuteAdjustment = reader.GetBoolean(9);
        }

        if (adjustsTime)
        {
            if (startBefore == request.StartTime && endBefore == request.EndTime && !hasMinuteAdjustment)
                return BadRequest("เวลาเข้าและเวลาออกตรงกับค่าที่บันทึกไว้แล้ว");
            await SaveTimeAdjustment(connection, transaction, dailyId, request.StartTime!.Value, request.EndTime!.Value,
                startBefore, endBefore, statusBefore, reason, actor.Value, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Accepted();
        }

        var waiveLate = issueTypes.Contains("LATE");
        var waiveAbsent = issueTypes.Contains("ABSENT");
        if ((waiveLate && lateBefore <= 0) || (waiveAbsent && missingBefore <= 0))
            return Conflict("สถานะการมาทำงานเปลี่ยนแล้ว กรุณาโหลดรายการใหม่");

        var lateAfter = request.LateMinutes ?? (waiveLate ? 0 : lateBefore);
        var missingAfter = request.MissingMinutes ?? (waiveAbsent ? 0 : missingBefore);
        if (adjustsMinutes && lateAfter == lateBefore && missingAfter == missingBefore)
            return BadRequest("จำนวนนาทีตรงกับค่าที่บันทึกไว้แล้ว");
        var statusAfter = missingAfter > 0 ? "ABSENT" : lateAfter > 0 ? "LATE" : "PRESENT";
        var note = adjustsMinutes
            ? $"ปรับนาทีการมาทำงาน มาสาย {lateBefore} → {lateAfter} นาที ขาดงาน {missingBefore} → {missingAfter} นาที · {reason}"
            : $"ปรับสถานะการมาทำงานโดยยก{string.Join(" และ ", issueTypes.Select(IssueTypeText))} · {reason}";

        const string saveSql = """
            UPDATE public.attendance_daily_records
            SET manual_waive_late = CASE WHEN @adjusted_late IS NOT NULL THEN FALSE ELSE manual_waive_late OR @waive_late END,
                manual_waive_absent = CASE WHEN @adjusted_missing IS NOT NULL THEN FALSE ELSE manual_waive_absent OR @waive_absent END,
                adjusted_late_minutes = CASE WHEN @waive_late THEN NULL ELSE COALESCE(@adjusted_late, adjusted_late_minutes) END,
                adjusted_missing_minutes = CASE WHEN @waive_absent THEN NULL ELSE COALESCE(@adjusted_missing, adjusted_missing_minutes) END,
                final_status = @status_after, late_minutes = @late_after, missing_minutes = @missing_after,
                overridden_by = @actor, overridden_by_name = @actor_name,
                overridden_at = CURRENT_TIMESTAMP, override_reason = @note, updated_at = CURRENT_TIMESTAMP
            WHERE id = @daily_id;

            INSERT INTO public.attendance_daily_history
                (attendance_daily_id, action, status_before, status_after, details, details_json,
                 action_by, action_by_name)
            VALUES (@daily_id, 'MANUAL_OVERRIDE', @status_before, @status_after, @note,
                    jsonb_build_object('issueTypes', @issue_types, 'reason', @reason,
                        'lateMinutesBefore', @late_before, 'lateMinutesAfter', @late_after,
                        'missingMinutesBefore', @missing_before, 'missingMinutesAfter', @missing_after),
                    @actor, @actor_name);
            """;
        await using (var command = new NpgsqlCommand(saveSql, connection, transaction))
        {
            command.Parameters.AddWithValue("daily_id", dailyId);
            command.Parameters.AddWithValue("waive_late", waiveLate);
            command.Parameters.AddWithValue("waive_absent", waiveAbsent);
            command.Parameters.Add(new NpgsqlParameter<int?>("adjusted_late", NpgsqlTypes.NpgsqlDbType.Integer) { TypedValue = request.LateMinutes });
            command.Parameters.Add(new NpgsqlParameter<int?>("adjusted_missing", NpgsqlTypes.NpgsqlDbType.Integer) { TypedValue = request.MissingMinutes });
            command.Parameters.AddWithValue("status_before", statusBefore);
            command.Parameters.AddWithValue("status_after", statusAfter);
            command.Parameters.AddWithValue("late_before", lateBefore);
            command.Parameters.AddWithValue("late_after", lateAfter);
            command.Parameters.AddWithValue("missing_before", missingBefore);
            command.Parameters.AddWithValue("missing_after", missingAfter);
            command.Parameters.AddWithValue("actor", actor.Value.EmployeeId);
            command.Parameters.AddWithValue("actor_name", actor.Value.Name);
            command.Parameters.AddWithValue("note", note);
            command.Parameters.AddWithValue("reason", reason);
            command.Parameters.AddWithValue("issue_types", issueTypes.ToArray());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        await workflowNotificationService.SendReviewResultSafely(
            actor.Value.EmployeeId, employeeId, "ปรับผลการมาทำงานแล้ว",
            AttendanceResultEmail.DescribeChange(workDate, statusBefore, lateBefore, missingBefore,
                statusAfter, lateAfter, missingAfter),
            $"/open/attendance/{dailyId}", reason);
        return NoContent();
    }

    private static async Task SaveTimeAdjustment(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long dailyId,
        TimeOnly start, TimeOnly end, TimeOnly? startBefore, TimeOnly? endBefore,
        string statusBefore, string reason, (string EmployeeId, string Name) actor,
        CancellationToken cancellationToken)
    {
        const string sql = """
            WITH updated AS (
                UPDATE public.attendance_daily_records
                SET adjusted_start_time=@start_time, adjusted_end_time=@end_time,
                    adjusted_late_minutes=NULL, adjusted_missing_minutes=NULL,
                    time_adjusted_at=clock_timestamp(), updated_at=clock_timestamp(),
                    overridden_by=@actor, overridden_by_name=@actor_name,
                    overridden_at=clock_timestamp(), override_reason=@note
                WHERE id=@daily_id
                RETURNING employee_id, work_date
            )
            INSERT INTO public.attendance_recalculation_queue (employee_id, work_date, reason, requested_at)
            SELECT employee_id, work_date, 'ATTENDANCE_TIME_ADJUSTED', clock_timestamp() FROM updated
            ON CONFLICT (employee_id, work_date) DO UPDATE SET
                reason=EXCLUDED.reason, requested_at=EXCLUDED.requested_at, attempts=0, last_error=NULL;

            INSERT INTO public.attendance_daily_history
                (attendance_daily_id, action, status_before, status_after, details, details_json,
                 action_by, action_by_name)
            VALUES (@daily_id, 'MANUAL_OVERRIDE', @status, @status, @note,
                jsonb_build_object('reason', @reason, 'startTimeBefore', @start_before, 'endTimeBefore', @end_before,
                    'startTimeAfter', @start_time, 'endTimeAfter', @end_time, 'recalculationQueued', TRUE),
                @actor, @actor_name);
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("daily_id", dailyId);
        command.Parameters.AddWithValue("start_time", start);
        command.Parameters.AddWithValue("end_time", end);
        command.Parameters.Add(new NpgsqlParameter<TimeOnly?>("start_before", NpgsqlTypes.NpgsqlDbType.Time) { TypedValue = startBefore });
        command.Parameters.Add(new NpgsqlParameter<TimeOnly?>("end_before", NpgsqlTypes.NpgsqlDbType.Time) { TypedValue = endBefore });
        command.Parameters.AddWithValue("status", statusBefore);
        command.Parameters.AddWithValue("reason", reason);
        command.Parameters.AddWithValue("note", $"ปรับเวลาเข้า–ออกเป็น {start:HH:mm}–{end:HH:mm} · {reason}");
        command.Parameters.AddWithValue("actor", actor.EmployeeId);
        command.Parameters.AddWithValue("actor_name", actor.Name);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddAttendanceAdjustmentScope(
        NpgsqlCommand command, string actor, IReadOnlyList<string> allowedActions)
    {
        command.Parameters.AddWithValue("adjustment_actor", actor);
        command.Parameters.AddWithValue("adjustment_team", allowedActions.Contains(AdjustTeamAttendance));
        command.Parameters.AddWithValue("adjustment_all", allowedActions.Contains(AdjustAllAttendance));
    }
}
