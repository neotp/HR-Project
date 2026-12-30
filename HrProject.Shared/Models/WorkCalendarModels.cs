namespace HrProject.Shared.Models;

public sealed record WorkCalendarDayDto(
    long Id,
    DateOnly CalendarDate,
    string DayType,
    string Name,
    string? Note,
    string UpdatedBy,
    string UpdatedByName,
    DateTimeOffset UpdatedAt,
    string? NameEnglish = null)
{
    public (string Thai, string English) GetLocalizedNames() =>
        ResolveLocalizedNames(Name, NameEnglish, Note);

    public static (string Thai, string English) ResolveLocalizedNames(string name, string? nameEnglish, string? note)
    {
        if (nameEnglish is not null)
            return (name, nameEnglish);

        name = name.Trim();
        if (SplitLegacyName(name) is { } names)
            return names;
        if (!HasThai(name))
        {
            var thaiName = SplitLegacyName(note?.Trim() ?? string.Empty)?.Thai;
            return (thaiName ?? string.Empty, name);
        }

        return (name, string.Empty);
    }

    private static (string Thai, string English)? SplitLegacyName(string value)
    {
        var split = value.LastIndexOf('(');
        if (split <= 0 || !value.EndsWith(')'))
            return null;

        var first = value[..split].Trim();
        var second = value[(split + 1)..^1].Trim();
        if (!HasThai(first) && first.Any(char.IsAsciiLetter) && HasThai(second))
            return (second, first);
        if (HasThai(first) && !HasThai(second) && second.Any(char.IsAsciiLetter))
            return (first, second);

        return null;
    }

    private static bool HasThai(string value) => value.Any(character => character is >= '\u0e00' and <= '\u0e7f');
}

public sealed record SaveWorkCalendarDayRequest(
    DateOnly CalendarDate,
    string DayType,
    string Name,
    string? Note,
    string ActionBy,
    string ActionByName,
    string? NameEnglish = null);

public sealed record SaveWorkCalendarDayBatchItem(
    DateOnly CalendarDate,
    string Name,
    string? Note,
    string? NameEnglish = null,
    string? DayType = null);

public sealed record SaveWorkCalendarDaysBatchRequest(
    string DayType,
    IReadOnlyList<SaveWorkCalendarDayBatchItem> Items,
    string ActionBy,
    string ActionByName);
