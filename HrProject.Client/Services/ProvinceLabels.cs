using HrProject.Shared.Models;

namespace HrProject.Client.Services;

internal static class ProvinceLabels
{
    public static bool Matches(MasterDataItemDto item, string? value)
    {
        var term = value?.Trim();
        var englishKey = EmployeeProvinceNames.EnglishKey(term);
        return !string.IsNullOrEmpty(term) &&
            (string.Equals(item.NameTh, term, StringComparison.OrdinalIgnoreCase) ||
             (englishKey is not null && englishKey == EmployeeProvinceNames.EnglishKey(item.NameEn)) ||
             string.Equals(item.ItemCode, term, StringComparison.OrdinalIgnoreCase));
    }

    public static string ThaiForValue(IEnumerable<MasterDataItemDto> items, string? value)
    {
        var item = items.FirstOrDefault(option => Matches(option, value));
        return item?.NameTh ?? value ?? string.Empty;
    }
}
