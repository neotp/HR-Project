namespace HrProject.Shared.Models;

public static class EmployeeAddressText
{
    public static string Format(string? address, string? subdistrict, string? district, string? province, string? postalCode)
    {
        string?[] parts =
        [
            address?.Trim(),
            FormatPart(subdistrict, "ตำบล", "ต.", "แขวง"),
            FormatPart(district, "อำเภอ", "อ.", "เขต"),
            FormatPart(province, "จังหวัด", "จ."),
            postalCode?.Trim()
        ];
        return string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part) && part != "-"));
    }

    private static string? FormatPart(string? value, string label, string abbreviation, string? alternateLabel = null)
    {
        var part = value?.Trim();
        if (string.IsNullOrEmpty(part) || part == "-") return null;
        if (part.StartsWith(label, StringComparison.Ordinal) ||
            (alternateLabel is not null && part.StartsWith(alternateLabel, StringComparison.Ordinal)))
            return part == label || part == alternateLabel ? null : part;
        if (part.StartsWith(abbreviation, StringComparison.Ordinal))
            part = part[abbreviation.Length..].TrimStart();
        return part.Length == 0 ? null : label + part;
    }
}
