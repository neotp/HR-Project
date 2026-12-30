namespace HrProject.Client.Components;

public sealed record CriteriaFilterOption(string Value, string Label)
{
    public static IReadOnlyList<CriteriaFilterOption> FromValues(IEnumerable<string> values) =>
        values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(value => new CriteriaFilterOption(value, value))
            .ToArray();
}
