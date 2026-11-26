using System.Text.RegularExpressions;
using Npgsql;

namespace HrProject.Api.Tools;

internal static class EmergencyContactAddressBackfill
{
    private static readonly Regex ProvincePattern = new(@"(?:^|[\s,])(?:จังหวัด|จ\.)\s*([^\s,]+)", RegexOptions.Compiled);
    private static readonly Regex DistrictPattern = new(@"(?:^|[\s,])(?:อำเภอ|เขต|อ\.)\s*([^\s,]+)", RegexOptions.Compiled);
    private static readonly Regex SubdistrictPattern = new(@"(?:^|[\s,])(?:ตำบล|แขวง|ต\.)\s*([^\s,]+)", RegexOptions.Compiled);
    private static readonly Regex PostalPattern = new(@"(?<!\d)(\d{5})(?!\d)\s*$", RegexOptions.Compiled);

    internal static async Task<BackfillResult> RunAsync(
        string connectionString, bool apply, CancellationToken cancellationToken = default)
    {
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var master = await ReadAddressMasterAsync(connection, cancellationToken);
        var rows = await ReadEmergencyAddressesAsync(connection, cancellationToken);
        var changes = new List<ProposedChange>();
        var withAddress = 0;
        var resolved = 0;

        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.Address)) continue;
            withAddress++;
            var parsed = Parse(row.Address);
            var proposed = Resolve(row, parsed, master);
            if (proposed is null) continue;
            resolved++;
            if (proposed.HasChanges) changes.Add(proposed);
        }

        if (apply && changes.Count > 0)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            const string sql = """
                UPDATE public.employee_personal_info
                SET emergency_contact_province = CASE WHEN NULLIF(BTRIM(emergency_contact_province), '') IS NULL
                    THEN NULLIF(@province, '') ELSE emergency_contact_province END,
                    emergency_contact_district = CASE WHEN NULLIF(BTRIM(emergency_contact_district), '') IS NULL
                    THEN NULLIF(@district, '') ELSE emergency_contact_district END,
                    emergency_contact_subdistrict = CASE WHEN NULLIF(BTRIM(emergency_contact_subdistrict), '') IS NULL
                    THEN NULLIF(@subdistrict, '') ELSE emergency_contact_subdistrict END,
                    emergency_contact_postal_code = CASE WHEN NULLIF(BTRIM(emergency_contact_postal_code), '') IS NULL
                    THEN NULLIF(@postal, '') ELSE emergency_contact_postal_code END
                WHERE employee_id = @employee_id
                """;
            foreach (var change in changes)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("employee_id", change.EmployeeId);
                command.Parameters.AddWithValue("province", change.Province);
                command.Parameters.AddWithValue("district", change.District);
                command.Parameters.AddWithValue("subdistrict", change.Subdistrict);
                command.Parameters.AddWithValue("postal", change.PostalCode);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
        }

        return new BackfillResult(
            withAddress, resolved, changes.Count,
            changes.Count(change => !string.IsNullOrEmpty(change.Province)),
            changes.Count(change => !string.IsNullOrEmpty(change.District)),
            changes.Count(change => !string.IsNullOrEmpty(change.Subdistrict)),
            changes.Count(change => !string.IsNullOrEmpty(change.PostalCode)));
    }

    private static ParsedAddress Parse(string address) => new(
        ProvincePattern.Match(address).Groups[1].Value,
        DistrictPattern.Match(address).Groups[1].Value,
        SubdistrictPattern.Match(address).Groups[1].Value,
        PostalPattern.Match(address).Groups[1].Value);

    private static ProposedChange? Resolve(
        EmergencyAddressRow row, ParsedAddress parsed, IReadOnlyList<AddressMasterEntry> master)
    {
        var hasArea = NotBlank(parsed.Province) || NotBlank(parsed.District) || NotBlank(parsed.Subdistrict);
        if (!hasArea && !NotBlank(parsed.PostalCode)) return null;
        var matching = master.Where(entry =>
            Matches(parsed.Province, entry.Province) && Matches(parsed.District, entry.District) &&
            Matches(parsed.Subdistrict, entry.Subdistrict) &&
            Matches(row.Province, entry.Province) && Matches(row.District, entry.District) &&
            Matches(row.Subdistrict, entry.Subdistrict) &&
            (!NotBlank(row.PostalCode) || entry.PostalCodes.Count == 0 ||
                entry.PostalCodes.Contains(row.PostalCode))).ToList();
        if (matching.Count == 0) return null;

        // A postal code can disambiguate an otherwise valid administrative path.
        var postalMatches = NotBlank(parsed.PostalCode)
            ? matching.Where(entry => entry.PostalCodes.Contains(parsed.PostalCode)).ToList()
            : [];
        if (postalMatches.Count > 0) matching = postalMatches;

        var province = hasArea ? Consensus(matching.Select(entry => entry.Province)) : string.Empty;
        var district = hasArea ? Consensus(matching.Select(entry => entry.District)) : string.Empty;
        var subdistrict = hasArea ? Consensus(matching.Select(entry => entry.Subdistrict)) : string.Empty;
        var postal = NotBlank(parsed.PostalCode) && matching.Any(entry => entry.PostalCodes.Contains(parsed.PostalCode))
            ? parsed.PostalCode
            : !NotBlank(parsed.PostalCode) && hasArea && matching.Count == 1 && matching[0].PostalCodes.Count == 1
                ? matching[0].PostalCodes.Single()
                : string.Empty;

        var change = new ProposedChange(
            row.EmployeeId,
            NotBlank(row.Province) ? string.Empty : province,
            NotBlank(row.District) ? string.Empty : district,
            NotBlank(row.Subdistrict) ? string.Empty : subdistrict,
            NotBlank(row.PostalCode) ? string.Empty : postal);
        return change;
    }

    private static string Consensus(IEnumerable<string> values)
    {
        var distinct = values.Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
        return distinct.Count == 1 ? distinct[0] : string.Empty;
    }

    private static bool Matches(string source, string master) =>
        !NotBlank(source) || string.Equals(Normalize(source), Normalize(master), StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string value)
    {
        var normalized = Regex.Replace(value ?? string.Empty, @"[\s.\u200B\uFEFF]", string.Empty).ToUpperInvariant();
        foreach (var prefix in new[] { "จังหวัด", "อำเภอ", "ตำบล", "เขต", "แขวง" })
            if (normalized.StartsWith(prefix, StringComparison.Ordinal))
                return normalized[prefix.Length..];
        return normalized;
    }

    private static bool NotBlank(string value) => !string.IsNullOrWhiteSpace(value);

    private static async Task<List<EmergencyAddressRow>> ReadEmergencyAddressesAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT employee_id, COALESCE(emergency_contact_address, ''),
                   COALESCE(emergency_contact_province, ''), COALESCE(emergency_contact_district, ''),
                   COALESCE(emergency_contact_subdistrict, ''), COALESCE(emergency_contact_postal_code, '')
            FROM public.employee_personal_info
            WHERE NULLIF(BTRIM(emergency_contact_address), '') IS NOT NULL
              AND (NULLIF(BTRIM(emergency_contact_province), '') IS NULL
                OR NULLIF(BTRIM(emergency_contact_district), '') IS NULL
                OR NULLIF(BTRIM(emergency_contact_subdistrict), '') IS NULL
                OR NULLIF(BTRIM(emergency_contact_postal_code), '') IS NULL)
            """;
        var rows = new List<EmergencyAddressRow>();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        return rows;
    }

    private static async Task<List<AddressMasterEntry>> ReadAddressMasterAsync(
        NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT province.name_th, district.name_th, subdistrict.name_th, postal.name_th
            FROM public.system_master_items province
            JOIN public.system_master_items district ON district.category_code = 'DISTRICT'
                AND district.parent_item_id = province.id AND district.is_active = TRUE
            JOIN public.system_master_items subdistrict ON subdistrict.category_code = 'SUBDISTRICT'
                AND subdistrict.parent_item_id = district.id AND subdistrict.is_active = TRUE
            LEFT JOIN public.system_master_items postal ON postal.category_code = 'POSTAL_CODE'
                AND postal.parent_item_id = subdistrict.id AND postal.is_active = TRUE
            WHERE province.category_code = 'PROVINCE' AND province.is_active = TRUE
            """;
        var entries = new Dictionary<string, AddressMasterEntry>(StringComparer.OrdinalIgnoreCase);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var province = reader.GetString(0);
            var district = reader.GetString(1);
            var subdistrict = reader.GetString(2);
            var key = string.Join('\u001f', province, district, subdistrict);
            if (!entries.TryGetValue(key, out var entry))
            {
                entry = new(province, district, subdistrict, []);
                entries.Add(key, entry);
            }
            if (!reader.IsDBNull(3)) entry.PostalCodes.Add(reader.GetString(3));
        }
        return entries.Values.ToList();
    }

    internal sealed record BackfillResult(
        int WithAddress, int Resolved, int ChangedEmployees,
        int Provinces, int Districts, int Subdistricts, int PostalCodes);

    private sealed record EmergencyAddressRow(
        long EmployeeId, string Address, string Province, string District, string Subdistrict, string PostalCode);
    private sealed record ParsedAddress(string Province, string District, string Subdistrict, string PostalCode);
    private sealed record ProposedChange(long EmployeeId, string Province, string District, string Subdistrict, string PostalCode)
    {
        internal bool HasChanges => NotBlank(Province) || NotBlank(District) || NotBlank(Subdistrict) || NotBlank(PostalCode);
    }
    private sealed record AddressMasterEntry(
        string Province, string District, string Subdistrict, HashSet<string> PostalCodes);
}
