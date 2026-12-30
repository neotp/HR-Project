using System.Text.Json.Serialization;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class AttendanceCalendarEventsController
{
    [HttpPost("~/api/integrations/attendance-calendar-events")]
    [Authorize(Policy = "AttendanceEventIntegrationWrite")]
    public async Task<ActionResult<IntegratedAttendanceEventResponse>> CreateFromIntegration(
        CreateIntegratedAttendanceEventRequest request, CancellationToken cancellationToken)
    {
        var clientId = User.FindFirst("client_id")!.Value;
        var employeeCode = request.EmployeeCode?.Trim();
        var externalId = NullIfWhiteSpace(request.ExternalId) ?? $"hrm-auto:{Guid.NewGuid():N}";
        if (string.IsNullOrEmpty(employeeCode) || employeeCode.Length > 50)
            return BadRequest("กรุณาระบุรหัสพนักงานไม่เกิน 50 ตัวอักษร");
        if (externalId.Length > 100)
            return BadRequest("externalId ของ Event ต้องไม่เกิน 100 ตัวอักษร");
        if (request.EventDate == default)
            return BadRequest("กรุณาระบุวันที่ Event");

        var calendarEvent = request.ToCalendarEvent();
        if (Validate(calendarEvent) is { } validationError)
            return BadRequest(validationError);

        var existing = await FindIntegratedEvent(clientId, externalId, cancellationToken);
        if (existing is not null)
            return MatchIntegrationRetry(existing, employeeCode, calendarEvent);
        if (!await IsEventTypeAllowed(calendarEvent.EventType, null, cancellationToken))
            return BadRequest("ประเภท Event ไม่ถูกต้องหรือปิดใช้งานแล้ว");

        const string insert = """
            INSERT INTO public.attendance_calendar_events
                (employee_id, event_date, event_type, start_time, end_time, title, details,
                 status, created_by, created_by_name, integration_reference)
            SELECT @employee_id, @event_date, @event_type, @start_time, @end_time, @title, @details,
                   'APPROVED', client.client_id, client.display_name, @external_id
            FROM public.api_clients client
            WHERE client.client_id = @client_id AND client.is_active
              AND client.token_version = @token_version
              AND EXISTS (
                  SELECT 1 FROM public.employees e
                  LEFT JOIN public.employee_company_info company ON company.employee_id = e.id
                  WHERE e.employee_code = @employee_id AND e.is_active
                    AND COALESCE(BTRIM(company.employee_status), '') <> 'ลาออก'
              )
            ON CONFLICT (created_by, integration_reference) WHERE integration_reference IS NOT NULL DO NOTHING
            RETURNING id, employee_id, event_date, event_type, start_time, end_time,
                      title, details, status, created_by, created_by_name, created_at, updated_at,
                      reviewed_by, reviewed_by_name, reviewed_at, review_note
            """;
        AttendanceCalendarEventDto? created = null;
        await using (var command = dataSource.CreateCommand(insert))
        {
            command.Parameters.AddWithValue("employee_id", employeeCode);
            AddEventParameters(command, calendarEvent);
            command.Parameters.AddWithValue("client_id", clientId);
            command.Parameters.AddWithValue("token_version", int.Parse(User.FindFirst("token_version")!.Value,
                System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("external_id", externalId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                created = ReadEvent(reader);
        }

        if (created is null)
        {
            // A concurrent retry may have inserted the event after the first lookup.
            existing = await FindIntegratedEvent(clientId, externalId, cancellationToken);
            if (existing is not null)
                return MatchIntegrationRetry(existing, employeeCode, calendarEvent);
            return NotFound("ไม่พบพนักงานที่ยังใช้งาน หรือบัญชี API ถูกระงับระหว่างดำเนินการ");
        }

        await SyncOutlookSafely(created.Id, cancellationToken);
        return StatusCode(StatusCodes.Status201Created, new IntegratedAttendanceEventResponse("create success", created));
    }

    [HttpPut("~/api/integrations/attendance-calendar-events/{id:long}")]
    [Authorize(Policy = "AttendanceEventIntegrationWrite")]
    public async Task<ActionResult<IntegratedAttendanceEventResponse>> UpdateFromIntegration(
        long id, UpdateIntegratedAttendanceEventRequest request, CancellationToken cancellationToken)
    {
        if (request.EventDate == default)
            return BadRequest("กรุณาระบุวันที่ Event");

        var result = await UpdateOwnedEvent(id, User.FindFirst("client_id")!.Value, IntegrationEventOwnership,
            request.ToCalendarEvent(), cancellationToken);
        if (result.Result is OkObjectResult { Value: AttendanceCalendarEventDto updated })
            return Ok(new IntegratedAttendanceEventResponse("update success", updated));

        return result.Result!;
    }

    [HttpDelete("~/api/integrations/attendance-calendar-events/{id:long}")]
    [Authorize(Policy = "AttendanceEventIntegrationWrite")]
    public async Task<IActionResult> DeleteFromIntegration(long id, CancellationToken cancellationToken)
    {
        var result = await DeleteOwnedEvent(id, User.FindFirst("client_id")!.Value, IntegrationEventOwnership, cancellationToken);
        return result is NoContentResult ? Ok(new IntegratedAttendanceEventDeleteResponse("delete success", id)) : result;
    }

    private async Task<AttendanceCalendarEventDto?> FindIntegratedEvent(
        string clientId, string externalId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT id, employee_id, event_date, event_type, start_time, end_time,
                   title, details, status, created_by, created_by_name, created_at, updated_at,
                   reviewed_by, reviewed_by_name, reviewed_at, review_note
            FROM public.attendance_calendar_events
            WHERE created_by = @client_id AND integration_reference = @external_id
            """);
        command.Parameters.AddWithValue("client_id", clientId);
        command.Parameters.AddWithValue("external_id", externalId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadEvent(reader) : null;
    }

    private ActionResult<IntegratedAttendanceEventResponse> MatchIntegrationRetry(
        AttendanceCalendarEventDto existing, string employeeCode, SaveAttendanceCalendarEventRequest request)
    {
        if (existing.EmployeeId != employeeCode || existing.EventDate != request.EventDate ||
            !string.Equals(existing.EventType, request.EventType.Trim(), StringComparison.OrdinalIgnoreCase) ||
            existing.StartTime != request.StartTime || existing.EndTime != request.EndTime ||
            existing.Title != NullIfWhiteSpace(request.Title) || existing.Details != NullIfWhiteSpace(request.Details))
            return Conflict("externalId นี้ถูกใช้กับ Event ที่มีข้อมูลต่างกันแล้ว");

        return Ok(new IntegratedAttendanceEventResponse("create success", existing));
    }
}

public sealed record CreateIntegratedAttendanceEventRequest(
    string EmployeeCode,
    string? ExternalId,
    DateOnly EventDate,
    string EventType,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string? Title,
    string? Details)
    : UpdateIntegratedAttendanceEventRequest(EventDate, EventType, StartTime, EndTime, Title, Details);

public record UpdateIntegratedAttendanceEventRequest(
    DateOnly EventDate,
    string EventType,
    [property: JsonRequired] TimeOnly StartTime,
    [property: JsonRequired] TimeOnly EndTime,
    string? Title,
    string? Details)
{
    internal SaveAttendanceCalendarEventRequest ToCalendarEvent() =>
        new(EventDate, EventType,
            new TimeOnly(StartTime.Ticks / 10 * 10), new TimeOnly(EndTime.Ticks / 10 * 10),
            Title, Details);
}

public sealed record IntegratedAttendanceEventResponse : AttendanceCalendarEventDto
{
    public IntegratedAttendanceEventResponse(string message, AttendanceCalendarEventDto attendanceEvent)
        : base(attendanceEvent)
    {
        Message = message;
    }

    public string Message { get; }
}

public sealed record IntegratedAttendanceEventDeleteResponse(string Message, long Id);
