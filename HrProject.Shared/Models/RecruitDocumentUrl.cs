namespace HrProject.Shared.Models;

public static class RecruitDocumentUrl
{
    public const string SupportedFormats = "http://, https:// หรือ notes://";

    public static bool IsValid(string url) =>
        url.Length <= 2048 &&
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "notes") &&
        url.StartsWith(uri.Scheme + "://", StringComparison.OrdinalIgnoreCase) &&
        url.Length > uri.Scheme.Length + 3;
}
