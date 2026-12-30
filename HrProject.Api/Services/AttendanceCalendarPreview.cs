using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Services;

internal static class AttendanceCalendarPreview
{
    public static bool IsValidMonth(DateOnly month) =>
        month.Year is >= 2 and <= 9998 && month.Day == 1;

    public static async Task<IReadOnlyList<LeaveQuotaCalendarDay>> LoadAsync(
        NpgsqlDataSource dataSource, string employeeId, DateOnly month, bool showLeaveType,
        CancellationToken cancellationToken)
    {
        var lastDay = month.AddMonths(1).AddDays(-1);
        var days = new List<LeaveQuotaCalendarDay>();
        var breaks = new Dictionary<DateOnly, (TimeOnly? Start, TimeOnly? End)>();
        await using (var command = dataSource.CreateCommand("""
            SELECT days.work_date, schedule.is_work_day, holiday.name,
                   daily.final_status,
                   CASE WHEN daily.time_adjusted_at <= daily.calculated_at THEN daily.adjusted_start_time
                        ELSE daily.first_scan_at::time END,
                   CASE WHEN daily.time_adjusted_at <= daily.calculated_at THEN daily.adjusted_end_time
                        ELSE daily.last_scan_at::time END,
                   COALESCE(daily.late_minutes, 0), COALESCE(daily.missing_minutes, 0),
                   schedule.break_start, schedule.break_end
            FROM (
                SELECT @from::date + offset_number AS work_date
                FROM generate_series(0, @to::date - @from::date) offsets(offset_number)
            ) days
            CROSS JOIN LATERAL public.get_employee_work_schedule(@employee, days.work_date) schedule
            LEFT JOIN public.work_calendar_days holiday
                ON holiday.calendar_date = days.work_date AND holiday.day_type = 'PUBLIC_HOLIDAY'
            LEFT JOIN public.attendance_daily_records daily
                ON daily.employee_id = @employee AND daily.work_date = days.work_date AND schedule.is_work_day
            ORDER BY days.work_date
            """))
        {
            command.Parameters.AddWithValue("employee", employeeId);
            command.Parameters.AddWithValue("from", month);
            command.Parameters.AddWithValue("to", lastDay);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var day = reader.GetFieldValue<DateOnly>(0);
                days.Add(new LeaveQuotaCalendarDay(day, reader.GetBoolean(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    ReadTime(reader, 4), ReadTime(reader, 5), reader.GetInt32(6), reader.GetInt32(7)));
                breaks.Add(day, (ReadTime(reader, 8), ReadTime(reader, 9)));
            }
        }

        var items = new Dictionary<DateOnly, List<LeaveQuotaCalendarItem>>();
        await using (var command = dataSource.CreateCommand("""
            SELECT leave.leave_date AS date, CASE WHEN @show_leave_type THEN type.name_th ELSE 'ใบลา' END AS title,
                   leave.status, leave.start_time, NULL::time AS end_time, leave.leave_hours, 'LEAVE' AS kind,
                   NULL::text AS event_type_name
            FROM public.leave_documents leave
            JOIN public.leave_types type ON type.id = leave.leave_type_id
            WHERE leave.creator_employee_id = @employee AND leave.leave_date BETWEEN @from AND @to
              AND leave.status NOT IN ('REJECTED', 'CANCELLED')
            UNION ALL
            SELECT event.event_date, COALESCE(NULLIF(BTRIM(event.title), ''), type.name_th, event.event_type),
                   event.status, event.start_time, event.end_time, NULL::numeric, event.event_type,
                   COALESCE(NULLIF(BTRIM(type.name_th), ''), event.event_type)
            FROM public.attendance_calendar_events event
            LEFT JOIN public.attendance_event_types type ON type.code = event.event_type
            WHERE event.employee_id = @employee AND event.event_date BETWEEN @from AND @to
              AND event.status NOT IN ('REJECTED', 'CANCELLED')
            ORDER BY date, start_time, title
            """))
        {
            command.Parameters.AddWithValue("employee", employeeId);
            command.Parameters.AddWithValue("from", month);
            command.Parameters.AddWithValue("to", lastDay);
            command.Parameters.AddWithValue("show_leave_type", showLeaveType);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var day = reader.GetFieldValue<DateOnly>(0);
                var start = reader.GetFieldValue<TimeOnly>(3);
                var schedule = breaks.GetValueOrDefault(day);
                var end = reader.IsDBNull(5)
                    ? reader.GetFieldValue<TimeOnly>(4)
                    : LeaveDateRules.CalculateEndTime(start, reader.GetDecimal(5), schedule.Start, schedule.End);
                if (!items.TryGetValue(day, out var dayItems))
                    items.Add(day, dayItems = []);
                dayItems.Add(new LeaveQuotaCalendarItem(reader.GetString(1), reader.GetString(2), start, end)
                {
                    Kind = reader.GetString(6),
                    EventTypeName = reader.IsDBNull(7) ? null : reader.GetString(7)
                });
            }
        }

        return days.Select(day => items.TryGetValue(day.Date, out var dayItems)
            ? day with { Items = dayItems }
            : day).ToList();
    }

    private static TimeOnly? ReadTime(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? null : reader.GetFieldValue<TimeOnly>(index);
}
