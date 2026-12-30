using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using HrProject.Shared.Models;
using Microsoft.Extensions.Caching.Memory;

namespace HrProject.Api.Services;

public sealed class MicrosoftGraphDirectoryService(IHttpClientFactory clients, IConfiguration configuration) : IDisposable
{
    private static readonly object AccessTokenKey = new();
    private readonly MemoryCache cache = new(new MemoryCacheOptions { SizeLimit = 512 });
    private readonly SemaphoreSlim tokenLock = new(1);

    public async IAsyncEnumerable<IReadOnlyList<EntraUserOption>> SearchPagesAsync(
        string term, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var client = clients.CreateClient();
        // Single quotes are escaped for the OData string literal before encoding the filter as a query value.
        var filter = "userType eq 'Member'";
        if (term.Length > 0)
        {
            var literal = $"'{term.Replace("'", "''", StringComparison.Ordinal)}'";
            filter += $" and (startswith(displayName,{literal}) or startswith(mail,{literal}) or startswith(userPrincipalName,{literal}))";
        }

        var uri = new Uri($"https://graph.microsoft.com/v1.0/users?$select=displayName,mail,userPrincipalName&$top=100&$filter={Uri.EscapeDataString(filter)}");
        var cacheKey = term.ToUpperInvariant();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await ReadPageAsync(client, uri, cacheKey, cancellationToken);
            yield return page.Value;
            if (page.NextLink is null) yield break;

            if (!Uri.TryCreate(page.NextLink, UriKind.Absolute, out var next) ||
                next.Scheme != Uri.UriSchemeHttps || next.Host != "graph.microsoft.com" ||
                !next.IsDefaultPort || next.AbsolutePath != "/v1.0/users")
                throw new InvalidOperationException("Microsoft Graph returned an invalid directory page link.");
            uri = next;
            cacheKey = next.AbsoluteUri;
        }
    }

    private async Task<DirectoryPage> ReadPageAsync(HttpClient client, Uri uri, string cacheKey, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue<DirectoryPage>(cacheKey, out var existing) && existing is not null)
            return existing;

        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(client, cancellationToken));
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var page = await response.Content.ReadFromJsonAsync<DirectoryPage>(cancellationToken)
            ?? new DirectoryPage([], null);
        cache.Set(cacheKey, page, new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(TimeSpan.FromMinutes(5)));
        return page;
    }

    private async Task<string> AccessTokenAsync(HttpClient client, CancellationToken cancellationToken)
    {
        if (cache.TryGetValue<string>(AccessTokenKey, out var token) && token is not null) return token;

        await tokenLock.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue<string>(AccessTokenKey, out token) && token is not null) return token;

            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = Required("AzureAd:ClientId"),
                ["client_secret"] = Required("AzureAd:ClientSecret"),
                ["scope"] = "https://graph.microsoft.com/.default",
                ["grant_type"] = "client_credentials"
            });
            var tenantId = Uri.EscapeDataString(Required("AzureAd:TenantId"));
            using var response = await client.PostAsync(
                $"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token", form, cancellationToken);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<DirectoryToken>(cancellationToken);
            if (string.IsNullOrWhiteSpace(result?.AccessToken))
                throw new InvalidOperationException("Microsoft Graph returned no access token.");

            cache.Set(AccessTokenKey, result.AccessToken, new MemoryCacheEntryOptions().SetSize(1)
                .SetAbsoluteExpiration(TimeSpan.FromSeconds(Math.Max(result.ExpiresIn - 120, 1))));
            return result.AccessToken;
        }
        finally
        {
            tokenLock.Release();
        }
    }

    private string Required(string key) => configuration[key] is { Length: > 0 } value
        ? value : throw new InvalidOperationException($"Missing setting {key}.");

    private sealed record DirectoryPage(EntraUserOption[] Value,
        [property: JsonPropertyName("@odata.nextLink")] string? NextLink);
    private sealed record DirectoryToken(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    public void Dispose()
    {
        cache.Dispose();
        tokenLock.Dispose();
    }
}
