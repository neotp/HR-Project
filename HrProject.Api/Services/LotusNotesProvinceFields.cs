using System.Text.Json.Nodes;
using HrProject.Api.Controllers;
using HrProject.Shared.Models;
using Npgsql;

namespace HrProject.Api.Services;

internal static class LotusNotesProvinceFields
{
    private const string ResponsibilityField = "Province_Resp";
    private static readonly string[] ProvinceFields = ["Province", "WorkPlace", ResponsibilityField];

    internal static async Task<string> TranslateAsync(
        NpgsqlDataSource dataSource, string payload, CancellationToken cancellationToken)
    {
        var fields = JsonNode.Parse(payload)?.AsObject();
        if (fields is null || !ProvinceFields.Any(field => GetText(fields[field]).Length > 0))
            return payload;

        const string sql = """
            SELECT BTRIM(name_th), BTRIM(name_en)
            FROM public.system_master_items
            WHERE category_code = 'PROVINCE' AND NULLIF(BTRIM(name_en), '') IS NOT NULL
            ORDER BY is_active DESC, display_order, id
            """;
        var thaiNames = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (EmployeeProvinceNames.EnglishKey(reader.GetString(1)) is { } key)
                thaiNames.TryAdd(key, reader.GetString(0));
        }

        string ThaiProvince(string value) => EmployeeProvinceNames.EnglishKey(value) is { } key
            ? thaiNames.GetValueOrDefault(key, value)
            : value;

        foreach (var field in ProvinceFields)
        {
            var value = GetText(fields[field]);
            if (value.Length == 0) continue;

            fields[field] = field == ResponsibilityField
                ? string.Join(", ", EmployeesController.SplitResponsibilityProvinces(value)
                    .Select(ThaiProvince).Distinct(StringComparer.OrdinalIgnoreCase))
                : ThaiProvince(value);
        }

        return fields.ToJsonString();
    }

    private static string GetText(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text.Replace("\u200B", string.Empty, StringComparison.Ordinal).Trim()
            : string.Empty;
}
