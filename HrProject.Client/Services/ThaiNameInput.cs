namespace HrProject.Client.Services;

internal static class ThaiNameInput
{
    internal static string Normalize(string? value) =>
        string.Join(' ', (value ?? string.Empty).Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    internal static string Display(string? fullName, string? firstName, string? lastName) =>
        Normalize(string.IsNullOrWhiteSpace(fullName)
            ? $"{firstName} {lastName}"
            : fullName);

    internal static bool TrySplit(string? fullName, out string firstName, out string lastName)
    {
        var normalized = Normalize(fullName);
        var separator = normalized.IndexOf(' ');
        firstName = separator > 0 ? normalized[..separator] : string.Empty;
        lastName = separator > 0 ? normalized[(separator + 1)..] : string.Empty;
        return firstName.Length > 0 && lastName.Length > 0;
    }

    internal static (string FirstName, string LastName) SplitDraft(string? fullName) =>
        TrySplit(fullName, out var firstName, out var lastName)
            ? (firstName, lastName)
            : (Normalize(fullName), string.Empty);
}
