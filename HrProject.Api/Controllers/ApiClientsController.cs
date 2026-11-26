using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/api-clients")]
[Authorize(Policy = "HrApiScope")]
public sealed class ApiClientsController(
    NpgsqlDataSource dataSource,
    PageAccessService pageAccessService,
    PageActionPermissionService actionPermissionService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ApiClientDto>>> GetAll(CancellationToken cancellationToken)
    {
        if (!await HasPermission("VIEW_CLIENTS", cancellationToken)) return Forbid();

        await using var command = dataSource.CreateCommand("""
            SELECT id, client_id, display_name, is_active, created_at,
                   secret_rotated_at, last_authenticated_at
            FROM public.api_clients
            ORDER BY created_at DESC, client_id
            """);
        var result = new List<ApiClientDto>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(ReadClient(reader));
        return Ok(result);
    }

    [HttpPost]
    public async Task<ActionResult<ApiClientCredentialDto>> Create(
        CreateApiClientRequest request, CancellationToken cancellationToken)
    {
        var actor = await ResolveActorEmployeeId(cancellationToken);
        if (actor is null || !await HasPermission(actor, "CREATE_CLIENT", cancellationToken))
            return Forbid();

        var name = request.DisplayName?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
            return BadRequest("กรุณาระบุชื่อระบบ ความยาวไม่เกิน 200 ตัวอักษร");

        var clientId = ApiClientTokenService.CreateClientId();
        var secret = ApiClientTokenService.CreateSecret();
        await using var command = dataSource.CreateCommand("""
            INSERT INTO public.api_clients
                (client_id, display_name, secret_hash, created_by, updated_by)
            VALUES (@client_id, @display_name, @secret_hash, @actor, @actor)
            RETURNING id, client_id, display_name, is_active, created_at,
                      secret_rotated_at, last_authenticated_at
            """);
        command.Parameters.AddWithValue("client_id", clientId);
        command.Parameters.AddWithValue("display_name", name);
        command.Parameters.AddWithValue("secret_hash", ApiClientTokenService.HashSecret(secret));
        command.Parameters.AddWithValue("actor", actor);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        Response.Headers.CacheControl = "no-store";
        return Ok(new ApiClientCredentialDto(ReadClient(reader), secret));
    }

    [HttpPost("{id:guid}/rotate-secret")]
    public async Task<ActionResult<ApiClientCredentialDto>> RotateSecret(
        Guid id, CancellationToken cancellationToken)
    {
        var actor = await ResolveActorEmployeeId(cancellationToken);
        if (actor is null || !await HasPermission(actor, "ROTATE_SECRET", cancellationToken))
            return Forbid();

        var secret = ApiClientTokenService.CreateSecret();
        await using var command = dataSource.CreateCommand("""
            UPDATE public.api_clients
            SET secret_hash = @secret_hash, token_version = token_version + 1,
                secret_rotated_at = CURRENT_TIMESTAMP, updated_at = CURRENT_TIMESTAMP,
                updated_by = @actor
            WHERE id = @id
            RETURNING id, client_id, display_name, is_active, created_at,
                      secret_rotated_at, last_authenticated_at
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("secret_hash", ApiClientTokenService.HashSecret(secret));
        command.Parameters.AddWithValue("actor", actor);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return NotFound();
        Response.Headers.CacheControl = "no-store";
        return Ok(new ApiClientCredentialDto(ReadClient(reader), secret));
    }

    [HttpPut("{id:guid}/status")]
    public async Task<IActionResult> SetStatus(
        Guid id, SetApiClientStatusRequest request, CancellationToken cancellationToken)
    {
        var actor = await ResolveActorEmployeeId(cancellationToken);
        if (actor is null || !await HasPermission(actor, "ENABLE_DISABLE_CLIENT", cancellationToken))
            return Forbid();

        await using var command = dataSource.CreateCommand("""
            UPDATE public.api_clients
            SET is_active = @is_active, token_version = token_version + 1,
                updated_at = CURRENT_TIMESTAMP, updated_by = @actor
            WHERE id = @id
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("is_active", request.IsActive);
        command.Parameters.AddWithValue("actor", actor);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 0 ? NotFound() : NoContent();
    }

    private static ApiClientDto ReadClient(NpgsqlDataReader reader) => new(
        reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetBoolean(3),
        reader.GetFieldValue<DateTimeOffset>(4), reader.GetFieldValue<DateTimeOffset>(5),
        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6));

    private async Task<bool> HasPermission(string action, CancellationToken token)
    {
        var actor = await ResolveActorEmployeeId(token);
        return actor is not null && await HasPermission(actor, action, token);
    }

    private async Task<bool> HasPermission(string actor, string action, CancellationToken token) =>
        await pageAccessService.HasAccess(actor, "API_CLIENTS", token) &&
        await actionPermissionService.HasPermission(actor, "API_CLIENTS", action, token);

    private async Task<string?> ResolveActorEmployeeId(CancellationToken token)
    {
        var direct = User.FindFirst("employee_id")?.Value;
        if (!string.IsNullOrWhiteSpace(direct)) return direct;
        var tenantId = User.FindFirst("tid")?.Value;
        var objectId = User.FindFirst("oid")?.Value;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId)) return null;
        await using var command = dataSource.CreateCommand("""
            SELECT employee_id FROM public.microsoft_accounts
            WHERE tenant_id = @tenant_id AND entra_object_id = @object_id
              AND is_active = TRUE
            LIMIT 1
            """);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        command.Parameters.AddWithValue("object_id", objectId);
        return (string?)await command.ExecuteScalarAsync(token);
    }
}
