using System.Globalization;
using System.Text.RegularExpressions;

namespace HrProject.Api.Services;

internal static partial class LotusNotesWorkSchedule
{
    // For shared time ranges, use the first Type in the Notes schedule table.
    private static readonly IReadOnlyDictionary<(int Start, int End), int> Types =
        new Dictionary<(int, int), int>
        {
            [(900, 1800)] = 0,
            [(700, 1600)] = 1,
            [(1100, 2000)] = 2,
            [(830, 1730)] = 6,
            [(800, 1700)] = 7,
            [(1000, 1900)] = 9,
            [(1030, 1930)] = 11,
            [(0, 0)] = 12,
            [(600, 1700)] = 16,
            [(600, 1500)] = 20,
            [(930, 2030)] = 21,
            [(800, 1800)] = 23,
            [(800, 1900)] = 24,
            [(700, 1700)] = 25,
            [(900, 1600)] = 34,
            [(730, 1930)] = 41
        };

    internal static int? GetType(string? schedule)
    {
        if (string.IsNullOrWhiteSpace(schedule)) return null;

        // The first interval is the primary shift. Some HRM schedules append Saturday hours.
        var match = TimeRange().Match(schedule);
        if (!match.Success ||
            !TimeOnly.TryParseExact(match.Groups[1].Value.Replace('.', ':'), "H:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(match.Groups[2].Value.Replace('.', ':'), "H:mm",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            return null;

        return Types.TryGetValue((start.Hour * 100 + start.Minute, end.Hour * 100 + end.Minute), out var type)
            ? type : null;
    }

    [GeneratedRegex(@"(?<![0-9])([0-9]{1,2}[:.][0-9]{2})\s*[-–—−]\s*([0-9]{1,2}[:.][0-9]{2})(?![0-9])")]
    private static partial Regex TimeRange();
}
