using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace HrProject.Api.Services;

internal sealed class LinkedMicrosoftEmployeeRequirement : IAuthorizationRequirement;

internal sealed class MicrosoftEmployeeAccess(NpgsqlDataSource dataSource)
    : AuthorizationHandler<LinkedMicrosoftEmployeeRequirement>
{
    internal const string IdentityPolicy = "HrIdentityScope";
    internal const string UnlinkedMessage =
        "บัญชี Microsoft นี้ยังไม่เชื่อมกับข้อมูลพนักงาน กรุณาติดต่อ HR หรือผู้ดูแลระบบ";

    internal const string LoginCandidatesSql = """
        SELECT e.id, e.employee_code
        FROM public.employees e
        JOIN public.employee_basic_info b ON b.employee_id = e.id
        WHERE e.is_active = TRUE
          AND UPPER(BTRIM(COALESCE(b.email_address, ''))) = @email
        ORDER BY e.id
        LIMIT 2
        """;

    internal static string? GetLoginEmail(ClaimsPrincipal user) =>
        user.FindFirstValue("preferred_username") ??
        user.FindFirstValue("upn") ??
        user.FindFirstValue("email") ??
        user.FindFirstValue(ClaimTypes.Email);

    protected override async Task HandleRequirementAsync(
        AuthorizationHandlerContext context, LinkedMicrosoftEmployeeRequirement requirement)
    {
        if (context.User.HasClaim("auth_source", "LOCAL"))
        {
            context.Succeed(requirement);
            return;
        }

        var tenantId = context.User.FindFirstValue("tid");
        var objectId = context.User.FindFirstValue("oid");
        var email = GetLoginEmail(context.User);
        if (context.Resource is not HttpContext request ||
            string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId) ||
            string.IsNullOrWhiteSpace(email)) return;

        // Existing controllers resolve the stored Entra link. Require it to agree
        // with the current unique employee match, even for an already-issued token.
        const string sql = $"""
            SELECT COUNT(*) = 1 AND BOOL_AND(EXISTS (
                SELECT 1 FROM public.microsoft_accounts account
                WHERE account.tenant_id = @tenant_id AND account.entra_object_id = @object_id
                  AND account.is_active = TRUE AND account.employee_id = candidate.employee_code
            ))
            FROM ({LoginCandidatesSql}) candidate
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        command.Parameters.AddWithValue("object_id", objectId);
        command.Parameters.AddWithValue("email", email.Trim().ToUpperInvariant());
        if ((bool?)await command.ExecuteScalarAsync(request.RequestAborted) == true)
            context.Succeed(requirement);
    }
}
