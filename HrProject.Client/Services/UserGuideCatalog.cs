using System.Text.Json.Serialization;

namespace HrProject.Client.Services;

public sealed class UserGuideCatalog
{
    public string UpdatedLabel { get; set; } = "";
    public List<UserGuidePage> Pages { get; set; } = [];
    public List<UserGuidePage> ManagerPages { get; set; } = [];
}

public sealed class UserGuidePage
{
    public string Id { get; set; } = "";
    public string Group { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Route { get; set; }
    public string? PageKey { get; set; }
    public List<UserGuideChapter> Chapters { get; set; } = [];
}

public sealed class UserGuideChapter
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Html { get; set; } = "";
    public string SearchText { get; set; } = "";
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(UserGuideCatalog))]
internal partial class UserGuideJsonContext : JsonSerializerContext { }
