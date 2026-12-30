using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class LeaveQuotaRequestsController
{
    [HttpPut("{id:long}/check")]
    public async Task<ActionResult<LeaveQuotaCheckDto>> SetCheck(
        long id, SetLeaveQuotaCheckRequest request, CancellationToken cancellationToken)
    {
        var actor = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actor) ||
            !await pageAccessService.HasAccess(actor, "LEAVE_REQUEST_QUOTA", cancellationToken) ||
            !await actionPermissionService.HasPermission(actor, "LEAVE_REQUEST_QUOTA", "CHECK", cancellationToken))
            return Forbid();

        var actorName = await GetEmployeeName(actor, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var command = new NpgsqlCommand("""
            SELECT id FROM public.leave_quota_requests
            WHERE id = @id AND document_id IS NULL FOR UPDATE
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            if (await command.ExecuteScalarAsync(cancellationToken) is null)
                return NotFound();
        }

        LeaveQuotaCheckDto? result = null;
        await using (var command = new NpgsqlCommand("""
            SELECT action, action_by_name, action_at
            FROM public.leave_quota_request_history
            WHERE leave_quota_request_id = @id AND action IN ('CHECK', 'UNCHECK')
            ORDER BY id DESC
            LIMIT 1
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken) && reader.GetString(0) == "CHECK")
                result = new LeaveQuotaCheckDto(reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2));
        }

        if (request.IsChecked != (result is not null))
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO public.leave_quota_request_history
                    (leave_quota_request_id, action, action_by, action_by_name)
                VALUES (@id, @action, @actor, @name)
                RETURNING action_at
                """, connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("action", request.IsChecked ? "CHECK" : "UNCHECK");
            command.Parameters.AddWithValue("actor", actor);
            command.Parameters.AddWithValue("name", actorName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            result = request.IsChecked
                ? new LeaveQuotaCheckDto(actorName, reader.GetFieldValue<DateTimeOffset>(0))
                : null;
        }

        await transaction.CommitAsync(cancellationToken);
        return result is null ? NoContent() : Ok(result);
    }

    [HttpGet("{id:long}/items/{itemId:long}/calendar")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<IReadOnlyList<LeaveQuotaCalendarDay>>> GetEmployeeCalendar(
        long id, long itemId, [FromQuery] DateOnly month, CancellationToken cancellationToken)
    {
        var actor = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actor) ||
            !await pageAccessService.HasAccess(actor, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();
        if (!AttendanceCalendarPreview.IsValidMonth(month))
            return BadRequest("กรุณาระบุวันที่ 1 ของเดือนที่ต้องการดู");

        string? employeeId;
        await using (var command = dataSource.CreateCommand("""
            SELECT item.employee_id
            FROM public.leave_quota_requests document
            JOIN public.leave_quota_requests item ON item.id = @item_id
                AND (item.id = document.id OR item.document_id = document.id)
            WHERE document.id = @id AND document.document_id IS NULL
            """))
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("item_id", itemId);
            employeeId = await command.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (employeeId is null)
            return NotFound();

        var isOwnCalendar = string.Equals(actor, employeeId, StringComparison.OrdinalIgnoreCase);
        if (!isOwnCalendar)
        {
            var actions = await actionPermissionService.GetAllowedActions(actor, "LEAVE_REQUEST_QUOTA", cancellationToken);
            if (!actions.Contains("CHECK") && !actions.Contains("APPROVE") && !actions.Contains("REJECT"))
                return Forbid();
        }

        var showLeaveType = isOwnCalendar ||
            await pageAccessService.HasAccess(actor, "LEAVE_ALL_DOCUMENTS", cancellationToken);
        return Ok(await AttendanceCalendarPreview.LoadAsync(dataSource, employeeId, month, showLeaveType, cancellationToken));
    }
}
