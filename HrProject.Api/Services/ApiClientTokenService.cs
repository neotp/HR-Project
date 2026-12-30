using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace HrProject.Api.Services;

public sealed class ApiClientTokenService(IConfiguration configuration)
{
    public const string AuthenticationScheme = "ApiClientBearer";
    public const string Issuer = "HrProject.Api.Integration";
    public const string Audience = "HrProject.EmployeeIntegration";
    public const string ReadScope = "employees.read";
    public const string EventWriteScope = "attendance-events.write";
    public const string WorkCalendarReadScope = "work-calendar.read";
    public const int LifetimeMinutes = 15;

    public string CreateToken(Guid id, string clientId, int tokenVersion)
    {
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, id.ToString()),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim("client_id", clientId),
            new Claim("token_version", tokenVersion.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim("scope", ResolveScope(configuration, clientId)),
            new Claim("auth_source", "API_CLIENT")
        };
        var token = new JwtSecurityToken(
            Issuer, Audience, claims,
            notBefore: DateTime.UtcNow,
            expires: DateTime.UtcNow.AddMinutes(LifetimeMinutes),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(GetSigningKey(configuration)),
                SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    public static string ResolveScope(IConfiguration configuration, string? clientId)
    {
        if (IsConfiguredClient(configuration, "Integration:AttendanceEvents:ClientIds", clientId))
            return EventWriteScope;
        if (IsConfiguredClient(configuration, "Integration:WorkCalendar:ClientIds", clientId))
            return WorkCalendarReadScope;
        return ReadScope;
    }

    private static bool IsConfiguredClient(IConfiguration configuration, string configKey, string? clientId) =>
        !string.IsNullOrWhiteSpace(clientId) &&
        configuration.GetSection(configKey).GetChildren()
            .Any(entry => string.Equals(entry.Value, clientId, StringComparison.Ordinal));

    // Derive a purpose-specific key from the existing server secret. Tokens from
    // local employee login and API clients cannot validate under each other's key.
    public static byte[] GetSigningKey(IConfiguration configuration) =>
        HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(LocalJwtService.GetSigningKey(configuration)),
            Encoding.UTF8.GetBytes("HrProject.Api.Integration.JWT.v1"));

    public static string CreateClientId() =>
        "hrm_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static string CreateSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(48))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string HashSecret(string secret) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    public static bool VerifySecret(string secret, string storedHash)
    {
        if (storedHash.Length != 64 || secret.Length > 256) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(secret)),
                Convert.FromHexString(storedHash));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
