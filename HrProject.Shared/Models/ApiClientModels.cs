namespace HrProject.Shared.Models;

public sealed record ApiClientDto(
    Guid Id,
    string ClientId,
    string DisplayName,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset SecretRotatedAt,
    DateTimeOffset? LastAuthenticatedAt);

public sealed record CreateApiClientRequest(string DisplayName);
public sealed record SetApiClientStatusRequest(bool IsActive);
public sealed record ApiClientCredentialDto(ApiClientDto Client, string ClientSecret);

public sealed record ApiClientTokenRequest(string ClientId, string ClientSecret);
public sealed record ApiClientTokenDto(string AccessToken, string TokenType, int ExpiresIn);
