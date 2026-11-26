using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.Api.Tools;

// One-time Lotus Notes export sync. Only nonblank values for existing employee codes are updated.
internal static class EmployeeExportWorkbookUpdater
{
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private sealed record Column(string Source, string Table, string Target, int MaxLength);

    private static readonly Column[] Columns =
    [
        new("B", "basic", "full_name_th", 300),
        new("C", "basic", "full_name_en", 300),
        new("D", "basic", "email_alias", 200), // Lotus Notes name, never email_address.
        new("E", "personal", "national_id", 30),
        new("F", "personal", "religion", 100),
        new("G", "personal", "blood_type", 20),
        new("H", "personal", "house_registration_address", 0),
        new("I", "personal", "emergency_contact_name", 300),
        new("J", "personal", "emergency_contact_phone", 50),
        new("K", "personal", "emergency_contact_address", 0),
        new("L", "company", "buddy_name", 300),
        new("M", "company", "branch_name", 200),
        new("N", "personal", "residence_province", 150),
        new("O", "company", "responsibility_province", 150),
        new("P", "company", "checklist_type", 100),
        new("Q", "company", "products_responsible", 0)
    ];

    internal sealed record Result(int SourceRows, int MatchedEmployees, int ChangedEmployees,
        IReadOnlyList<string> MissingCodes, IReadOnlyDictionary<string, int> ChangesByField,
        IReadOnlyDictionary<string, int> MissingTabs, IReadOnlyList<string> UnmatchedProvinces,
        IReadOnlyList<string> SkippedLongPhoneCodes, IReadOnlyList<string> LongProvinceScalarCodes,
        int ExcludedProvisionalEmployees, bool Preview);

    internal static async Task<Result> RunAsync(string connectionString, string workbookPath,
        bool preview, CancellationToken token = default)
    {
        var (rows, skippedLongPhoneCodes, longProvinceScalarCodes, excludedProvisionalEmployees) =
            ReadEmployeeSheet(workbookPath);
        await using var source = NpgsqlDataSource.Create(connectionString);
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        try
        {
            await using (var create = new NpgsqlCommand("""
                CREATE TEMP TABLE employee_export_import
                (employee_code TEXT PRIMARY KEY,
                 full_name_th TEXT, full_name_en TEXT, email_alias TEXT,
                 national_id TEXT, religion TEXT, blood_type TEXT,
                 house_registration_address TEXT, emergency_contact_name TEXT,
                 emergency_contact_phone TEXT, emergency_contact_address TEXT,
                 buddy_name TEXT, branch_name TEXT, residence_province TEXT,
                 responsibility_province TEXT, responsibility_province_full TEXT,
                 checklist_type TEXT, products_responsible TEXT)
                ON COMMIT DROP
                """, connection, transaction))
                await create.ExecuteNonQueryAsync(token);

            var names = string.Join(",", Columns.Select(column => column.Target));
            var parameters = string.Join(",", Columns.Select((_, index) => $"@v{index}"));
            await using (var insert = new NpgsqlCommand(
                $"INSERT INTO employee_export_import(employee_code,{names},responsibility_province_full) " +
                $"VALUES (@code,{parameters},@province_full)",
                connection, transaction))
            {
                insert.Parameters.Add("code", NpgsqlDbType.Text);
                for (var index = 0; index < Columns.Length; index++)
                    insert.Parameters.Add($"v{index}", NpgsqlDbType.Text);
                insert.Parameters.Add("province_full", NpgsqlDbType.Text);
                await insert.PrepareAsync(token);
                foreach (var row in rows)
                {
                    insert.Parameters["code"].Value = row["A"]!;
                    for (var index = 0; index < Columns.Length; index++)
                        insert.Parameters[$"v{index}"].Value = (object?)row.GetValueOrDefault(Columns[index].Source)
                            ?? DBNull.Value;
                    insert.Parameters["province_full"].Value =
                        (object?)row.GetValueOrDefault("O_FULL") ?? DBNull.Value;
                    await insert.ExecuteNonQueryAsync(token);
                }
            }

            const string employeeMatch = """
                (CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                      THEN LPAD(employee.employee_code,6,'0')
                      ELSE UPPER(BTRIM(employee.employee_code)) END)=source.employee_code
                """;
            const string employeeJoin = "public.employees employee ON " + employeeMatch;
            var missingCodes = new List<string>();
            await using (var missing = new NpgsqlCommand($"""
                SELECT source.employee_code FROM employee_export_import source
                WHERE NOT EXISTS (SELECT 1 FROM public.employees employee WHERE {employeeMatch})
                ORDER BY source.employee_code
                """, connection, transaction))
            await using (var reader = await missing.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) missingCodes.Add(reader.GetString(0));

            await using (var duplicates = new NpgsqlCommand("""
                SELECT COUNT(*) FROM
                (SELECT CASE WHEN employee_code ~ '^[0-9]+$' AND LENGTH(employee_code)<6
                             THEN LPAD(employee_code,6,'0') ELSE UPPER(BTRIM(employee_code)) END
                        FROM public.employees GROUP BY 1 HAVING COUNT(*)>1) duplicate
                """, connection, transaction))
            {
                if (Convert.ToInt32(await duplicates.ExecuteScalarAsync(token)) > 0)
                    throw new InvalidOperationException("Duplicate canonical employee codes exist in the database.");
            }

            var missingTabs = new Dictionary<string, int>();
            foreach (var table in new[] { "basic", "personal", "company" })
            {
                var actual = table switch
                {
                    "basic" => "employee_basic_info",
                    "personal" => "employee_personal_info",
                    _ => "employee_company_info"
                };
                await using var command = new NpgsqlCommand($"""
                    SELECT COUNT(*) FROM employee_export_import source
                    JOIN {employeeJoin}
                    LEFT JOIN public.{actual} target ON target.employee_id=employee.id
                    WHERE target.employee_id IS NULL
                    """, connection, transaction);
                missingTabs[table] = Convert.ToInt32(await command.ExecuteScalarAsync(token));
            }

            await using (var provinces = new NpgsqlCommand("""
                CREATE TEMP TABLE employee_export_provinces ON COMMIT DROP AS
                SELECT source.employee_code, BTRIM(part.value) AS province_name,
                       part.ordinality::integer AS display_order,
                       (SELECT master.id FROM public.system_master_items master
                        WHERE master.category_code='PROVINCE' AND master.is_active=TRUE
                          AND (LOWER(BTRIM(master.name_th))=LOWER(BTRIM(part.value))
                            OR (LOWER(BTRIM(part.value))='bueng kan' AND BTRIM(master.name_th)='บึงกาฬ')
                            OR (LOWER(BTRIM(part.value))='lop buri' AND BTRIM(master.name_th)='ลพบุรี')
                            OR LOWER(BTRIM(COALESCE(master.name_en,'')))=LOWER(BTRIM(part.value))
                            OR (REGEXP_REPLACE(part.value,'[^A-Za-z]','','g')<>''
                                AND LOWER(REGEXP_REPLACE(COALESCE(master.name_en,''),'[^A-Za-z]','','g'))
                                    =LOWER(REGEXP_REPLACE(part.value,'[^A-Za-z]','','g'))))
                        ORDER BY master.id LIMIT 1) AS province_id
                FROM employee_export_import source
                CROSS JOIN LATERAL regexp_split_to_table(
                    source.responsibility_province_full, '[[:space:]]*[,|;][[:space:]]*')
                    WITH ORDINALITY AS part(value,ordinality)
                WHERE BTRIM(part.value)<>''
                """, connection, transaction))
                await provinces.ExecuteNonQueryAsync(token);
            var unmatchedProvinces = new List<string>();
            await using (var unmatched = new NpgsqlCommand("""
                SELECT DISTINCT province_name FROM employee_export_provinces
                WHERE province_id IS NULL ORDER BY 1
                """, connection, transaction))
            await using (var reader = await unmatched.ExecuteReaderAsync(token))
                while (await reader.ReadAsync(token)) unmatchedProvinces.Add(reader.GetString(0));

            var changes = new Dictionary<string, int>();
            var changedEmployeeIds = new HashSet<long>();
            foreach (var column in Columns)
            {
                var actual = column.Table switch
                {
                    "basic" => "employee_basic_info",
                    "personal" => "employee_personal_info",
                    _ => "employee_company_info"
                };
                await using var command = new NpgsqlCommand($"""
                    SELECT employee.id FROM employee_export_import source
                    JOIN {employeeJoin}
                    JOIN public.{actual} target ON target.employee_id=employee.id
                    WHERE source.{column.Target} IS NOT NULL
                      AND source.{column.Target} IS DISTINCT FROM target.{column.Target}
                    """, connection, transaction);
                var count = 0;
                await using var reader = await command.ExecuteReaderAsync(token);
                while (await reader.ReadAsync(token))
                {
                    count++;
                    changedEmployeeIds.Add(reader.GetInt64(0));
                }
                changes[$"{column.Table}.{column.Target}"] = count;
            }

            if (!preview)
            {
                if (unmatchedProvinces.Count > 0)
                    throw new InvalidOperationException(
                        $"Unmapped responsibility provinces: {string.Join(", ", unmatchedProvinces)}");
                foreach (var table in new[] { "basic", "personal", "company" })
                {
                    var actual = table switch
                    {
                        "basic" => "employee_basic_info",
                        "personal" => "employee_personal_info",
                        _ => "employee_company_info"
                    };
                    var fields = Columns.Where(column => column.Table == table).ToArray();
                    var assignments = string.Join(", ", fields.Select(column =>
                        $"{column.Target}=COALESCE(source.{column.Target},target.{column.Target})"));
                    var changed = string.Join(" OR ", fields.Select(column =>
                        $"(source.{column.Target} IS NOT NULL AND source.{column.Target} IS DISTINCT FROM target.{column.Target})"));
                    await using var update = new NpgsqlCommand($"""
                        UPDATE public.{actual} target
                        SET {assignments}, updated_at=CURRENT_TIMESTAMP
                        FROM employee_export_import source JOIN {employeeJoin}
                        WHERE target.employee_id=employee.id AND ({changed})
                        """, connection, transaction);
                    await update.ExecuteNonQueryAsync(token);
                }
                await using (var deleteLinks = new NpgsqlCommand($"""
                    DELETE FROM public.employee_responsibility_provinces link
                    USING employee_export_import source JOIN {employeeJoin}
                    WHERE link.employee_id=employee.id
                      AND source.responsibility_province_full IS NOT NULL
                    """, connection, transaction))
                    await deleteLinks.ExecuteNonQueryAsync(token);
                await using (var insertLinks = new NpgsqlCommand($"""
                    INSERT INTO public.employee_responsibility_provinces
                        (employee_id,province_id,display_order)
                    SELECT DISTINCT ON (employee.id,province.province_id)
                        employee.id,province.province_id,province.display_order
                    FROM employee_export_provinces province
                    JOIN public.employees employee ON
                    (CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                          THEN LPAD(employee.employee_code,6,'0')
                          ELSE UPPER(BTRIM(employee.employee_code)) END)=province.employee_code
                    WHERE province.province_id IS NOT NULL
                    ORDER BY employee.id,province.province_id,province.display_order
                    ON CONFLICT (employee_id,province_id) DO NOTHING
                    """, connection, transaction))
                    await insertLinks.ExecuteNonQueryAsync(token);

                foreach (var column in Columns)
                {
                    var actual = column.Table switch
                    {
                        "basic" => "employee_basic_info",
                        "personal" => "employee_personal_info",
                        _ => "employee_company_info"
                    };
                    await using var verify = new NpgsqlCommand($"""
                        SELECT COUNT(*) FROM employee_export_import source
                        JOIN {employeeJoin}
                        JOIN public.{actual} target ON target.employee_id=employee.id
                        WHERE source.{column.Target} IS NOT NULL
                          AND source.{column.Target} IS DISTINCT FROM target.{column.Target}
                        """, connection, transaction);
                    if (Convert.ToInt32(await verify.ExecuteScalarAsync(token)) != 0)
                        throw new InvalidOperationException($"Post-update verification failed for {column.Table}.{column.Target}.");
                }
                await using (var verifyProvinces = new NpgsqlCommand($"""
                    SELECT COUNT(*) FROM (
                        (SELECT employee.id,province.province_id
                         FROM employee_export_provinces province
                         JOIN public.employees employee ON
                         (CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                               THEN LPAD(employee.employee_code,6,'0')
                               ELSE UPPER(BTRIM(employee.employee_code)) END)=province.employee_code
                         EXCEPT
                         SELECT link.employee_id,link.province_id
                         FROM public.employee_responsibility_provinces link
                         JOIN public.employees employee ON employee.id=link.employee_id
                         JOIN employee_export_import source ON
                         (CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                               THEN LPAD(employee.employee_code,6,'0')
                               ELSE UPPER(BTRIM(employee.employee_code)) END)=source.employee_code
                         WHERE source.responsibility_province_full IS NOT NULL)
                        UNION ALL
                        (SELECT link.employee_id,link.province_id
                         FROM public.employee_responsibility_provinces link
                         JOIN public.employees employee ON employee.id=link.employee_id
                         JOIN employee_export_import source ON
                         (CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                               THEN LPAD(employee.employee_code,6,'0')
                               ELSE UPPER(BTRIM(employee.employee_code)) END)=source.employee_code
                         WHERE source.responsibility_province_full IS NOT NULL
                         EXCEPT
                         SELECT employee.id,province.province_id
                         FROM employee_export_provinces province
                         JOIN public.employees employee ON
                         (CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                               THEN LPAD(employee.employee_code,6,'0')
                               ELSE UPPER(BTRIM(employee.employee_code)) END)=province.employee_code)
                    ) mismatches
                    """, connection, transaction))
                {
                    if (Convert.ToInt32(await verifyProvinces.ExecuteScalarAsync(token)) != 0)
                        throw new InvalidOperationException("Post-update verification failed for responsibility provinces.");
                }
            }

            if (preview) await transaction.RollbackAsync(token);
            else await transaction.CommitAsync(token);
            return new Result(rows.Count, rows.Count - missingCodes.Count, changedEmployeeIds.Count,
                missingCodes, changes, missingTabs, unmatchedProvinces, skippedLongPhoneCodes,
                longProvinceScalarCodes, excludedProvisionalEmployees, preview);
        }
        catch
        {
            await transaction.RollbackAsync(token);
            throw;
        }
    }

    private static (List<Dictionary<string, string?>> Rows, List<string> SkippedLongPhoneCodes,
        List<string> LongProvinceScalarCodes, int ExcludedProvisionalEmployees)
        ReadEmployeeSheet(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Employee export workbook not found.", path);
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        var entry = archive.GetEntry("xl/worksheets/sheet1.xml")
            ?? throw new InvalidOperationException("Employee sheet is missing.");
        using var stream = entry.Open();
        var worksheet = XDocument.Load(stream);
        var sharedStrings = new List<string>();
        if (archive.GetEntry("xl/sharedStrings.xml") is { } stringsEntry)
        {
            using var stringsStream = stringsEntry.Open();
            sharedStrings = XDocument.Load(stringsStream).Descendants(Ns + "si")
                .Select(item => string.Concat(item.Descendants(Ns + "t").Select(text => text.Value))).ToList();
        }
        var sheetRows = worksheet.Descendants(Ns + "sheetData").Elements(Ns + "row").ToList();
        if (sheetRows.Count < 2) throw new InvalidOperationException("Employee sheet has no data rows.");
        Dictionary<string, string?> ReadCells(XElement row) => row.Elements(Ns + "c")
            .ToDictionary(cell => Regex.Match((string?)cell.Attribute("r") ?? "", "^[A-Z]+").Value,
                cell =>
                {
                    var value = (string?)cell.Element(Ns + "v");
                    if ((string?)cell.Attribute("t") == "s" && int.TryParse(value, out var stringIndex))
                        value = sharedStrings[stringIndex];
                    else if ((string?)cell.Attribute("t") == "inlineStr")
                        value = string.Concat(cell.Descendants(Ns + "t").Select(text => text.Value));
                    return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
                });
        var header = ReadCells(sheetRows[0]);
        if (header.GetValueOrDefault("B") != "Name Thai" || header.GetValueOrDefault("C") != "Name Eng"
            || header.GetValueOrDefault("D") != "Email" || !header.GetValueOrDefault("N")!.StartsWith("Province of Residence", StringComparison.Ordinal))
            throw new InvalidOperationException("Employee sheet headers do not match the expected export format.");
        var sourceRows = sheetRows.Skip(1).Select(ReadCells).ToList();
        if (sourceRows.Count > 2000) throw new InvalidOperationException("Employee sheet exceeds the 2,000-row safety limit.");
        var excludedProvisionalEmployees = sourceRows.Count(row =>
            (row.GetValueOrDefault("A") ?? "").StartsWith("OS", StringComparison.OrdinalIgnoreCase));
        var rows = sourceRows.Where(row =>
            !(row.GetValueOrDefault("A") ?? "").StartsWith("OS", StringComparison.OrdinalIgnoreCase)).ToList();
        var invalidCode = rows.FindIndex(row => !Regex.IsMatch(row.GetValueOrDefault("A") ?? "", "^[0-9]{6}$"));
        if (invalidCode >= 0)
            throw new InvalidOperationException(
                $"Employee sheet row {invalidCode + 2} has an invalid employee code: '{rows[invalidCode].GetValueOrDefault("A")}'.");
        foreach (var row in rows) row["A"] = row["A"]!.ToUpperInvariant();
        var duplicates = rows.GroupBy(row => row["A"], StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToList();
        if (duplicates.Count > 0)
            throw new InvalidOperationException($"Duplicate employee codes in workbook: {string.Join(", ", duplicates.Take(10))}");
        var skippedLongPhoneCodes = new List<string>();
        var longProvinceScalarCodes = new List<string>();
        foreach (var row in rows) row["O_FULL"] = row.GetValueOrDefault("O");
        foreach (var column in Columns.Where(column => column.MaxLength > 0))
        {
            foreach (var tooLong in rows.Where(row => row.GetValueOrDefault(column.Source)?.Length > column.MaxLength))
            {
                if (column.Source == "J")
                {
                    skippedLongPhoneCodes.Add(tooLong["A"]!);
                    tooLong["J"] = null;
                    continue;
                }
                if (column.Source == "O")
                {
                    // The link table stores the complete province list; the legacy scalar is limited to 150 chars.
                    longProvinceScalarCodes.Add(tooLong["A"]!);
                    tooLong["O"] = null;
                    continue;
                }
                throw new InvalidOperationException(
                    $"Column {column.Source} exceeds {column.MaxLength} characters for employee {tooLong["A"]}.");
            }
        }
        return (rows, skippedLongPhoneCodes, longProvinceScalarCodes, excludedProvisionalEmployees);
    }
}
