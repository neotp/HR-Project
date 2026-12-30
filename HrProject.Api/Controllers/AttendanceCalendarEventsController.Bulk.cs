using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.Api.Controllers;

public sealed partial class AttendanceCalendarEventsController
{
    [HttpPost("bulk")]
    public async Task<ActionResult<CreateAttendanceCalendarEventsResult>> CreateBulk(
        CreateAttendanceCalendarEventsRequest request, CancellationToken cancellationToken)
    {
        if (request.Dates is null || request.Dates.Length > CreateAttendanceCalendarEventsRequest.MaximumDates)
            return BadRequest($"กรุณาเลือกวันที่ที่ถูกต้อง 1–{CreateAttendanceCalendarEventsRequest.MaximumDates} วัน");

        var events = request.Dates.Distinct().Select(date => new SaveAttendanceCalendarEventRequest(date,
            request.EventType, request.StartTime, request.EndTime, request.Title, request.Details)).ToArray();
        return await CreateBulkItems(events, cancellationToken);
    }

    [HttpPost("bulk/items")]
    public async Task<ActionResult<CreateAttendanceCalendarEventsResult>> CreateBulkItems(
        SaveAttendanceCalendarEventRequest[] events, CancellationToken cancellationToken)
    {
        var actor = await GetAuthenticatedEmployee(cancellationToken);
        if (actor is null) return Unauthorized();
        if (!await pageAccessService.HasAccess(actor.Value.EmployeeId, "ATTENDANCE", cancellationToken) ||
            (User.HasClaim("auth_source", "LOCAL") &&
             await pageAccessService.HasLocalPgsSalesPromoterAccount(actor.Value.EmployeeId, cancellationToken)))
            return Forbid();

        if (events is null || events.Length == 0 || events.Length > CreateAttendanceCalendarEventsRequest.MaximumDates ||
            events.Any(item => item is null || item.EventDate == DateOnly.MinValue))
            return BadRequest($"กรุณาเลือกวันที่ที่ถูกต้อง 1–{CreateAttendanceCalendarEventsRequest.MaximumDates} วัน");
        if (events.Select(item => item.EventDate).Distinct().Count() != events.Length)
            return BadRequest("วันที่ในรายการต้องไม่ซ้ำกัน");

        var checkedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in events)
        {
            var validationError = Validate(item) ?? ValidateRequiredTitle(item);
            if (validationError is not null) return BadRequest($"{item.EventDate:dd/MM/yyyy} {validationError}");
            var type = item.EventType.Trim();
            if (checkedTypes.Add(type) && !await IsEventTypeAllowed(type, null, cancellationToken))
                return BadRequest($"{item.EventDate:dd/MM/yyyy} ประเภท Event ไม่ถูกต้องหรือปิดใช้งานแล้ว");
        }

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // Serialize bulk saves for this employee so a retry cannot insert the same events twice.
        await using (var saveLock = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(52834, hashtext(@employee_id))", connection, transaction))
        {
            saveLock.Parameters.AddWithValue("employee_id", actor.Value.EmployeeId);
            await saveLock.ExecuteNonQueryAsync(cancellationToken);
        }

        const string sql = """
            INSERT INTO public.attendance_calendar_events
                (employee_id, event_date, event_type, start_time, end_time, title, details,
                 status, created_by, created_by_name)
            SELECT @employee_id, selected.event_date, selected.event_type, selected.start_time,
                   selected.end_time, selected.title, selected.details,
                   'APPROVED', @employee_id, @created_by_name
            FROM unnest(@dates, @types, @starts, @ends, @titles, @details)
                AS selected(event_date, event_type, start_time, end_time, title, details)
            WHERE NOT EXISTS (
                SELECT 1 FROM public.attendance_calendar_events existing
                WHERE existing.employee_id = @employee_id AND existing.event_date = selected.event_date
                  AND existing.event_type = selected.event_type AND existing.start_time = selected.start_time
                  AND existing.end_time = selected.end_time AND existing.status = 'APPROVED'
                  AND existing.title IS NOT DISTINCT FROM selected.title
                  AND existing.details IS NOT DISTINCT FROM selected.details
            )
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("dates", events.Select(item => item.EventDate).ToArray());
        command.Parameters.AddWithValue("types", events.Select(item => item.EventType.Trim().ToUpperInvariant()).ToArray());
        command.Parameters.AddWithValue("starts", events.Select(item => item.StartTime).ToArray());
        command.Parameters.AddWithValue("ends", events.Select(item => item.EndTime).ToArray());
        command.Parameters.AddWithValue("titles", NpgsqlDbType.Array | NpgsqlDbType.Text, events.Select(item => NullIfWhiteSpace(item.Title)).ToArray());
        command.Parameters.AddWithValue("details", NpgsqlDbType.Array | NpgsqlDbType.Text, events.Select(item => NullIfWhiteSpace(item.Details)).ToArray());
        command.Parameters.AddWithValue("employee_id", actor.Value.EmployeeId);
        command.Parameters.AddWithValue("created_by_name", actor.Value.Name);
        var created = await command.ExecuteNonQueryAsync(cancellationToken);
        // The existing database trigger queues each committed event for Outlook sync.
        await transaction.CommitAsync(cancellationToken);
        return Ok(new CreateAttendanceCalendarEventsResult(created, events.Length - created));
    }
}
