using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using NpgsqlTypes;

namespace HrProject.Api.Controllers;

public sealed partial class AttendanceController
{
    [HttpGet("reviews/daily/{dailyId:long}/calendar")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<IReadOnlyList<LeaveQuotaCalendarDay>>> GetReviewCalendar(
        long dailyId, [FromQuery] DateOnly month, CancellationToken cancellationToken)
    {
        var actor = await GetAuthenticatedEmployee(cancellationToken);
        if (actor is null) return Unauthorized();
        if (!await pageAccessService.HasAccess(actor.Value.EmployeeId, "ATTENDANCE_REVIEWS", cancellationToken))
            return Forbid();
        if (!AttendanceCalendarPreview.IsValidMonth(month))
            return BadRequest("กรุณาระบุวันที่ 1 ของเดือนที่ต้องการดู");

        await using var command = dataSource.CreateCommand("""
            SELECT daily.employee_id
            FROM public.attendance_daily_records daily
            JOIN public.employees employee ON employee.employee_code = daily.employee_id AND employee.is_active
            WHERE daily.id = @daily_id
            """);
        command.Parameters.AddWithValue("daily_id", dailyId);
        if (await command.ExecuteScalarAsync(cancellationToken) is not string employeeId)
            return NotFound();

        var showLeaveType = string.Equals(actor.Value.EmployeeId, employeeId, StringComparison.OrdinalIgnoreCase) ||
            await pageAccessService.HasAccess(actor.Value.EmployeeId, "LEAVE_ALL_DOCUMENTS", cancellationToken);
        return Ok(await AttendanceCalendarPreview.LoadAsync(dataSource, employeeId, month, showLeaveType, cancellationToken));
    }

    private async Task<bool> CanReadTeamAttendance(string employeeId, CancellationToken token)
    {
        var actor = await GetAuthenticatedEmployee(token);
        return actor is not null && await LeaveTeamHierarchy.CanReadAttendance(dataSource, pageAccessService,
            actor.Value.EmployeeId, employeeId, User.HasClaim("auth_source", "LOCAL"), token);
    }

    private async Task<Dictionary<long, List<AttendanceCalendarItemDto>>> LoadCalendarItems(
        IEnumerable<long> dailyIds, string actorEmployeeId, bool reviewer, CancellationToken cancellationToken,
        bool teamView = false)
    {
        var canViewOwnLeave = await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_DOCUMENTS", cancellationToken);
        var canViewAllLeave = reviewer &&
            await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_ALL_DOCUMENTS", cancellationToken);

        const string sql = """
            WITH selected_days AS (
                SELECT id, employee_id, work_date
                FROM public.attendance_daily_records
                WHERE id = ANY(@daily_ids)
            )
            SELECT day.id, TRUE AS is_leave,
                   CASE WHEN @can_view_all_leave OR day.employee_id = @actor THEN leave_type.name_th ELSE 'ใบลา' END AS title,
                   leave.status, leave.start_time, NULL::time AS end_time, leave.leave_hours,
                   CASE WHEN access.can_open THEN leave.id END AS document_id,
                   CASE WHEN access.can_open THEN leave.document_no END AS document_no,
                   (access.can_open AND NOT access.own_document) AS open_all,
                   schedule.break_start, schedule.break_end
            FROM selected_days day
            JOIN public.leave_documents leave
              ON leave.creator_employee_id = day.employee_id AND leave.leave_date = day.work_date
            JOIN public.leave_types leave_type ON leave_type.id = leave.leave_type_id
            CROSS JOIN LATERAL (
                SELECT (@can_view_own_leave AND day.employee_id = @actor) AS own_document,
                       (NOT @team_view AND (@can_view_all_leave OR (@can_view_own_leave AND day.employee_id = @actor))) AS can_open
            ) access
            LEFT JOIN LATERAL public.get_employee_work_schedule(day.employee_id, day.work_date) schedule ON TRUE
            WHERE leave.status NOT IN ('REJECTED', 'CANCELLED')

            UNION ALL

            SELECT day.id, FALSE,
                   COALESCE(CASE WHEN day.employee_id = @actor THEN NULLIF(BTRIM(event.title), '') END,
                            event_type.name_th, event.event_type),
                   event.status, event.start_time, event.end_time, NULL::numeric,
                   NULL::bigint, NULL::varchar, FALSE, NULL::time, NULL::time
            FROM selected_days day
            JOIN public.attendance_calendar_events event
              ON event.employee_id = day.employee_id AND event.event_date = day.work_date
            LEFT JOIN public.attendance_event_types event_type ON event_type.code = event.event_type

            ORDER BY id, start_time, is_leave DESC, title
            """;

        var result = new Dictionary<long, List<AttendanceCalendarItemDto>>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("daily_ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, dailyIds.ToArray());
        command.Parameters.AddWithValue("actor", actorEmployeeId);
        command.Parameters.AddWithValue("can_view_own_leave", canViewOwnLeave);
        command.Parameters.AddWithValue("can_view_all_leave", canViewAllLeave);
        command.Parameters.AddWithValue("team_view", teamView);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var dailyId = reader.GetInt64(0);
            var isLeave = reader.GetBoolean(1);
            var startTime = reader.GetFieldValue<TimeOnly>(4);
            var leaveHours = reader.IsDBNull(6) ? (decimal?)null : reader.GetDecimal(6);
            var endTime = leaveHours is { } hours
                ? LeaveDateRules.CalculateEndTime(startTime, hours,
                    reader.IsDBNull(10) ? null : reader.GetFieldValue<TimeOnly>(10),
                    reader.IsDBNull(11) ? null : reader.GetFieldValue<TimeOnly>(11))
                : reader.GetFieldValue<TimeOnly>(5);
            if (!result.TryGetValue(dailyId, out var items))
            {
                items = [];
                result.Add(dailyId, items);
            }
            items.Add(new AttendanceCalendarItemDto(isLeave, reader.GetString(2), reader.GetString(3), startTime, endTime,
                leaveHours, reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetBoolean(9)));
        }
        return result;
    }
}
