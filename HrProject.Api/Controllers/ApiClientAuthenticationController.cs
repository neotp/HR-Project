using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Npgsql;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/integration-auth")]
public sealed class ApiClientAuthenticationController(
    NpgsqlDataSource dataSource,
    ApiClientTokenService tokenService) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("token")]
    [EnableRateLimiting("integration-token")]
    public async Task<ActionResult<ApiClientTokenDto>> GetToken(
        ApiClientTokenRequest request, CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        var clientId = request.ClientId?.Trim();
        var secret = request.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > 80 ||
            string.IsNullOrWhiteSpace(secret) || secret.Length > 256)
            return Unauthorized("Invalid API client credentials.");

        Guid id;
        string storedHash;
        await using (var command = dataSource.CreateCommand("""
            SELECT id, secret_hash FROM public.api_clients WHERE client_id = @client_id
            """))
        {
            command.Parameters.AddWithValue("client_id", clientId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return Unauthorized("Invalid API client credentials.");
            id = reader.GetGuid(0);
            storedHash = reader.GetString(1);
        }

        if (!ApiClientTokenService.VerifySecret(secret, storedHash))
            return Unauthorized("Invalid API client credentials.");

        // Recheck the current secret and status atomically: a concurrent rotation or
        // disable must not issue another token from the old credentials.
        await using var update = dataSource.CreateCommand("""
            UPDATE public.api_clients
            SET last_authenticated_at = CURRENT_TIMESTAMP
            WHERE id = @id AND secret_hash = @secret_hash AND is_active = TRUE
            RETURNING client_id, token_version
            """);
        update.Parameters.AddWithValue("id", id);
        update.Parameters.AddWithValue("secret_hash", storedHash);
        await using var current = await update.ExecuteReaderAsync(cancellationToken);
        if (!await current.ReadAsync(cancellationToken))
            return Unauthorized("Invalid API client credentials.");

        var token = tokenService.CreateToken(id, current.GetString(0), current.GetInt32(1));
        return Ok(new ApiClientTokenDto(token, "Bearer", ApiClientTokenService.LifetimeMinutes * 60));
    }
}
