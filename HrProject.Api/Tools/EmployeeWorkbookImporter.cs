using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Npgsql;
using HrProject.Shared.Models;

namespace HrProject.Api.Tools;

internal static class EmployeeWorkbookImporter
{
    internal sealed record VerificationResult(
        long Employees,
        long BasicInfo,
        long CompanyInfo,
        long PersonalInfo,
        long FamilyInfo);

    internal sealed record ImportResult(int Inserted, int Skipped);

    internal sealed record PairImportResult(
        int Emp1Rows,
        int Emp2Rows,
        int InsertedEmployees,
        int UpdatedEmployees,
        int DeactivatedEmployees,
        int FamilyRows,
        int TaxRows,
        int BusinessUnits,
        int Departments,
        int Positions,
        int LinkedSupervisors,
        int StructuredCurrentAddresses,
        int StructuredIdCardAddresses);

    internal sealed record PairVerificationResult(
        int SourceEmployees,
        int MatchedEmployees,
        int BasicRows,
        int PersonalRows,
        int CompanyRows,
        int FamilyRows,
        int AccountingRows,
        int TaxRows,
        int MissingMasterPaths,
        int DuplicateCanonicalCodes);

    internal sealed record AddressAuditResult(
        int CurrentTotal,
        int CurrentMatched,
        int IdCardTotal,
        int IdCardMatched,
        int DatabaseCurrentOriginalMatches,
        int DatabaseIdCardOriginalMatches,
        int DatabaseCurrentStructured,
        int DatabaseIdCardStructured,
        int DatabaseCurrentPostalCodes,
        int DatabaseIdCardPostalCodes,
        IReadOnlyList<string> UnmatchedAdministrativeAreas);

    private static readonly XNamespace SpreadsheetNs =
        "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    internal static async Task<PairImportResult> ImportPairAsync(
        string connectionString,
        string emp1Path,
        string emp2Path,
        string migrationPath,
        short taxYear,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(emp1Path)) throw new FileNotFoundException("Employee workbook 1 was not found.", emp1Path);
        if (!File.Exists(emp2Path)) throw new FileNotFoundException("Employee workbook 2 was not found.", emp2Path);
        if (!File.Exists(migrationPath)) throw new FileNotFoundException("Employee pair migration was not found.", migrationPath);
        if (taxYear is < 2000 or > 2200) throw new ArgumentOutOfRangeException(nameof(taxYear));

        var emp1Rows = ReadRows(emp1Path);
        var emp2Rows = ReadTaxRows(emp2Path);
        ValidatePair(emp1Rows, emp2Rows);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var migration = new NpgsqlCommand(
            await File.ReadAllTextAsync(migrationPath, cancellationToken), connection))
            await migration.ExecuteNonQueryAsync(cancellationToken);

        var addressMaster = await ReadAddressMaster(connection, cancellationToken);
        emp1Rows = emp1Rows.Select(row => row with
        {
            CurrentAddressParts = ResolveAddress(row.CurrentAddressParts, addressMaster),
            IdCardAddressParts = ResolveAddress(row.IdCardAddressParts, addressMaster)
        }).ToList();

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var existingCodes = await ReadExistingCodes(connection, transaction, emp1Rows, cancellationToken);
            foreach (var row in emp1Rows)
            {
                var employeeId = await UpsertEmployee(connection, transaction, row, cancellationToken);
                await UpsertBasicInfo(connection, transaction, employeeId, row, cancellationToken);
                await UpsertPersonalInfo(connection, transaction, employeeId, row, cancellationToken);
                await UpsertCompanyInfo(connection, transaction, employeeId, row, cancellationToken);
                await EnsureEmptyFamilyRow(connection, transaction, employeeId, cancellationToken);
                await EnsureEmptyAccountingRow(connection, transaction, employeeId, cancellationToken);
            }

            await UpsertMasters(connection, transaction, emp1Rows, cancellationToken);
            await ResolveSupervisorReferences(connection, transaction, cancellationToken);

            foreach (var row in emp2Rows)
            {
                var employeeId = await FindEmployeeId(connection, transaction, row.EmployeeCode, cancellationToken);
                await UpsertFamilyInfo(connection, transaction, employeeId, row, cancellationToken);
                await UpsertTaxDeclaration(connection, transaction, employeeId, row, taxYear, cancellationToken);
            }

            foreach (var row in emp1Rows.Where(row => !existingCodes.Contains(row.EmployeeCode)))
            {
                var bangkokTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
                    OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Bangkok");
                var currentYear = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, bangkokTimeZone).Year;
                var quotaStartDate = row.StartDate is null || row.StartDate.Value.Year < currentYear
                    ? new DateOnly(currentYear, 1, 1)
                    : row.StartDate.Value;
                await HrProject.Api.Services.InitialLeaveQuotaService.CreateForNewEmployee(
                    connection, transaction, row.EmployeeCode, quotaStartDate,
                    "EMPLOYEE_PAIR_IMPORT", "Emp1.xlsx + Emp2.xlsx", cancellationToken);
                await EnsureDefaultWorkSchedule(connection, transaction, row.EmployeeCode, quotaStartDate, cancellationToken);
            }

            var deactivatedEmployees = await DeactivateEmployeesMissingFromSource(
                connection, transaction, emp1Rows, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            var linked = await CountLinkedSupervisors(connection, cancellationToken);
            return new PairImportResult(
                emp1Rows.Count, emp2Rows.Count,
                emp1Rows.Count - existingCodes.Count, existingCodes.Count,
                deactivatedEmployees,
                emp2Rows.Count, emp2Rows.Count,
                emp1Rows.Select(row => row.BusinessUnit).Where(NotBlank).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                emp1Rows.Where(row => NotBlank(row.BusinessUnit) && NotBlank(row.Department))
                    .Select(row => $"{row.BusinessUnit}\u001f{row.Department}").Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                emp1Rows.Where(row => NotBlank(row.BusinessUnit) && NotBlank(row.Department) && NotBlank(row.Position))
                    .Select(row => $"{row.BusinessUnit}\u001f{row.Department}\u001f{row.Position}").Distinct(StringComparer.OrdinalIgnoreCase).Count(),
                linked,
                emp1Rows.Count(row => row.CurrentAddressParts.IsStructured),
                emp1Rows.Count(row => row.IdCardAddressParts.IsStructured));
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private static async Task<int> DeactivateEmployeesMissingFromSource(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyCollection<EmployeeImportRow> rows,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE public.employees employee
            SET is_active=FALSE
            WHERE employee.is_active=TRUE
              AND NOT (
                  CASE
                      WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                          THEN LPAD(employee.employee_code,6,'0')
                      ELSE UPPER(BTRIM(employee.employee_code))
                  END = ANY(@source_codes))
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(
            "source_codes",
            rows.Select(row => row.EmployeeCode.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task<PairVerificationResult> VerifyPairAsync(
        string connectionString, string emp1Path, string emp2Path, short taxYear,
        CancellationToken cancellationToken = default)
    {
        var emp1Rows = ReadRows(emp1Path);
        var emp2Rows = ReadTaxRows(emp2Path);
        ValidatePair(emp1Rows, emp2Rows);
        var employeeCodes = emp1Rows.Select(row => row.EmployeeCode).ToArray();
        var taxCodes = emp2Rows.Select(row => row.EmployeeCode).ToArray();
        const string sql = """
            WITH source AS (SELECT UNNEST(@codes::text[]) code),
            matched AS
            (
                SELECT employee.id,source.code
                FROM source JOIN public.employees employee ON
                  CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                       THEN LPAD(employee.employee_code,6,'0') ELSE employee.employee_code END=source.code
            ),
            tax_source AS (SELECT UNNEST(@tax_codes::text[]) code),
            tax_matched AS
            (
                SELECT employee.id
                FROM tax_source JOIN public.employees employee ON
                  CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                       THEN LPAD(employee.employee_code,6,'0') ELSE employee.employee_code END=tax_source.code
            )
            SELECT
                (SELECT COUNT(*) FROM matched),
                (SELECT COUNT(*) FROM matched JOIN public.employee_basic_info info ON info.employee_id=matched.id),
                (SELECT COUNT(*) FROM matched JOIN public.employee_personal_info info ON info.employee_id=matched.id),
                (SELECT COUNT(*) FROM matched JOIN public.employee_company_info info ON info.employee_id=matched.id),
                (SELECT COUNT(*) FROM tax_matched JOIN public.employee_family_info info ON info.employee_id=tax_matched.id),
                (SELECT COUNT(*) FROM matched JOIN public.employee_accounting_info info ON info.employee_id=matched.id),
                (SELECT COUNT(*) FROM tax_matched JOIN public.employee_tax_deduction_declarations info
                    ON info.employee_id=tax_matched.id AND info.tax_year=@year),
                (SELECT COUNT(*) FROM matched
                    JOIN public.employee_company_info company ON company.employee_id=matched.id
                    LEFT JOIN public.system_master_items bu ON bu.category_code='BUSINESS_UNIT'
                     AND bu.parent_item_id IS NULL AND bu.item_code=company.business_unit AND bu.is_active=TRUE
                    LEFT JOIN public.system_master_items department ON department.category_code='DEPARTMENT'
                     AND department.parent_item_id=bu.id AND department.item_code=company.department AND department.is_active=TRUE
                    LEFT JOIN public.system_master_items position ON position.category_code='POSITION'
                     AND position.parent_item_id=department.id AND position.item_code=company.position_name AND position.is_active=TRUE
                    WHERE COALESCE(BTRIM(company.business_unit),'')<>'' AND COALESCE(BTRIM(company.department),'')<>''
                      AND (bu.id IS NULL OR department.id IS NULL OR
                           (COALESCE(BTRIM(company.position_name),'')<>'' AND position.id IS NULL))),
                (SELECT COUNT(*) FROM
                    (SELECT CASE WHEN employee_code ~ '^[0-9]+$' AND LENGTH(employee_code)<6
                                 THEN LPAD(employee_code,6,'0') ELSE employee_code END code
                     FROM public.employees GROUP BY 1 HAVING COUNT(*)>1) duplicate
                    JOIN source ON source.code=duplicate.code)
            """;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("codes", employeeCodes);
        command.Parameters.AddWithValue("tax_codes", taxCodes);
        command.Parameters.AddWithValue("year", taxYear);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new PairVerificationResult(
            emp1Rows.Count, (int)reader.GetInt64(0), (int)reader.GetInt64(1), (int)reader.GetInt64(2), (int)reader.GetInt64(3),
            (int)reader.GetInt64(4), (int)reader.GetInt64(5), (int)reader.GetInt64(6), (int)reader.GetInt64(7), (int)reader.GetInt64(8));
    }

    internal static async Task<AddressAuditResult> AuditAddressesAsync(
        string connectionString, string emp1Path, CancellationToken cancellationToken = default)
    {
        var rows = ReadRows(emp1Path);
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var master = await ReadAddressMaster(connection, cancellationToken);
        var currentMatched = rows.Count(row => ResolveAddress(row.CurrentAddressParts, master).IsStructured);
        var idCardMatched = rows.Count(row => ResolveAddress(row.IdCardAddressParts, master).IsStructured);
        const string verificationSql = """
            WITH source AS
            (
                SELECT * FROM UNNEST(@codes::text[],@current_addresses::text[],@id_card_addresses::text[])
                    AS source(code,current_address,id_card_address)
            ), matched AS
            (
                SELECT source.current_address source_current_address,
                       source.id_card_address source_id_card_address,
                       personal.current_address db_current_address,
                       personal.id_card_address db_id_card_address,
                       personal.residence_province,personal.residence_district,
                       personal.residence_subdistrict,personal.id_card_province,
                       personal.id_card_district,personal.id_card_subdistrict,
                       personal.residence_postal_code,personal.id_card_postal_code
                FROM source
                JOIN public.employees employee ON
                  CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                       THEN LPAD(employee.employee_code,6,'0') ELSE employee.employee_code END=source.code
                JOIN public.employee_personal_info personal ON personal.employee_id=employee.id
            )
            SELECT
                COUNT(*) FILTER (WHERE BTRIM(COALESCE(db_current_address,''))=BTRIM(COALESCE(source_current_address,''))),
                COUNT(*) FILTER (WHERE BTRIM(COALESCE(db_id_card_address,''))=BTRIM(COALESCE(source_id_card_address,''))),
                COUNT(*) FILTER (WHERE COALESCE(BTRIM(residence_province),'')<>''
                    AND COALESCE(BTRIM(residence_district),'')<>'' AND COALESCE(BTRIM(residence_subdistrict),'')<>''),
                COUNT(*) FILTER (WHERE COALESCE(BTRIM(id_card_province),'')<>''
                    AND COALESCE(BTRIM(id_card_district),'')<>'' AND COALESCE(BTRIM(id_card_subdistrict),'')<>''),
                COUNT(*) FILTER (WHERE COALESCE(BTRIM(residence_postal_code),'')<>''),
                COUNT(*) FILTER (WHERE COALESCE(BTRIM(id_card_postal_code),'')<>'')
            FROM matched
            """;
        await using var verification = new NpgsqlCommand(verificationSql, connection);
        verification.Parameters.AddWithValue("codes", rows.Select(row => row.EmployeeCode).ToArray());
        verification.Parameters.AddWithValue("current_addresses", rows.Select(row => row.CurrentAddress).ToArray());
        verification.Parameters.AddWithValue("id_card_addresses", rows.Select(row => row.IdCardAddress).ToArray());
        await using var verificationReader = await verification.ExecuteReaderAsync(cancellationToken);
        await verificationReader.ReadAsync(cancellationToken);
        var unmatched = rows
            .SelectMany(row => new[] { row.CurrentAddressParts, row.IdCardAddressParts })
            .Where(address => NotBlank(address.Province) && NotBlank(address.District) && NotBlank(address.Subdistrict) &&
                              !ResolveAddress(address, master).IsStructured)
            .GroupBy(address => $"{address.Province} / {address.District} / {address.Subdistrict}", StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count()).ThenBy(group => group.Key)
            .Take(40)
            .Select(group => $"{group.Count()}x {group.Key}{ClosestMasterHint(group.First(), master.Values)}")
            .ToList();
        return new(
            rows.Count(row => NotBlank(row.CurrentAddress)), currentMatched,
            rows.Count(row => NotBlank(row.IdCardAddress)), idCardMatched,
            (int)verificationReader.GetInt64(0), (int)verificationReader.GetInt64(1),
            (int)verificationReader.GetInt64(2), (int)verificationReader.GetInt64(3),
            (int)verificationReader.GetInt64(4), (int)verificationReader.GetInt64(5), unmatched);
    }

    private static string ClosestMasterHint(AddressParts address, IEnumerable<AddressMasterEntry> entries)
    {
        var province = NormalizeAddressName(address.Province);
        var district = NormalizeAddressName(address.District);
        var subdistrict = NormalizeAddressName(address.Subdistrict);
        var closest = entries
            .Select(entry => new
            {
                Entry = entry,
                ProvinceDistance = EditDistance(province, NormalizeAddressName(entry.Province)),
                DistrictDistance = EditDistance(district, NormalizeAddressName(entry.District)),
                SubdistrictDistance = EditDistance(subdistrict, NormalizeAddressName(entry.Subdistrict))
            })
            .Where(item => item.ProvinceDistance <= 2)
            .OrderBy(item => item.ProvinceDistance + item.DistrictDistance + item.SubdistrictDistance)
            .ThenBy(item => item.DistrictDistance).ThenBy(item => item.SubdistrictDistance)
            .FirstOrDefault();
        return closest is null ? string.Empty :
            $" => {closest.Entry.Province} / {closest.Entry.District} / {closest.Entry.Subdistrict} " +
            $"[{closest.ProvinceDistance},{closest.DistrictDistance},{closest.SubdistrictDistance}]";
    }

    private static int EditDistance(string left, string right)
    {
        if (left.Length == 0) return right.Length;
        if (right.Length == 0) return left.Length;
        var previous = Enumerable.Range(0, right.Length + 1).ToArray();
        var current = new int[right.Length + 1];
        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + (left[i - 1] == right[j - 1] ? 0 : 1));
            (previous, current) = (current, previous);
        }
        return previous[right.Length];
    }

    internal static async Task<ImportResult> ImportAsync(
        string connectionString,
        string workbookPath,
        string migrationPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(workbookPath))
            throw new FileNotFoundException("ไม่พบไฟล์ Excel", workbookPath);
        if (!File.Exists(migrationPath))
            throw new FileNotFoundException("ไม่พบ migration Employee", migrationPath);

        var rows = ReadRows(workbookPath);
        if (rows.Count == 0)
            throw new InvalidOperationException("ไฟล์ Excel ไม่มีข้อมูลพนักงาน");
        if (rows.Select(row => row.EmployeeCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Count)
            throw new InvalidOperationException("พบรหัสพนักงานซ้ำในไฟล์ Excel");

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var migration = new NpgsqlCommand(
            await File.ReadAllTextAsync(migrationPath, cancellationToken), connection))
        {
            await migration.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var inserted = 0;
            var skipped = 0;
            foreach (var row in rows)
            {
                var employeeId = await InsertEmployeeIfMissing(connection, transaction, row, cancellationToken);
                if (employeeId is null)
                {
                    skipped++;
                    continue;
                }

                await UpsertBasicInfo(connection, transaction, employeeId.Value, row, cancellationToken);
                await UpsertPersonalInfo(connection, transaction, employeeId.Value, row, cancellationToken);
                await UpsertCompanyInfo(connection, transaction, employeeId.Value, row, cancellationToken);
                await EnsureEmptyFamilyRow(connection, transaction, employeeId.Value, cancellationToken);
                inserted++;
            }

            await transaction.CommitAsync(cancellationToken);
            return new ImportResult(inserted, skipped);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    internal static async Task<VerificationResult> VerifyAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT
                (SELECT COUNT(*) FROM public.employees),
                (SELECT COUNT(*) FROM public.employee_basic_info),
                (SELECT COUNT(*) FROM public.employee_company_info),
                (SELECT COUNT(*) FROM public.employee_personal_info),
                (SELECT COUNT(*) FROM public.employee_family_info)
            """;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return new VerificationResult(
            reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2),
            reader.GetInt64(3), reader.GetInt64(4));
    }

    private static List<EmployeeImportRow> ReadRows(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var sharedStrings = ReadSharedStrings(archive);
        var sheetEntry = archive.GetEntry("xl/worksheets/sheet1.xml")
            ?? throw new InvalidOperationException("ไม่พบ worksheet แรกในไฟล์ Excel");
        using var stream = sheetEntry.Open();
        var document = XDocument.Load(stream);
        var result = new List<EmployeeImportRow>();

        foreach (var rowElement in document.Descendants(SpreadsheetNs + "row"))
        {
            var rowNumber = (int?)rowElement.Attribute("r") ?? 0;
            if (rowNumber <= 1)
                continue;

            var cells = rowElement.Elements(SpreadsheetNs + "c")
                .ToDictionary(
                    cell => ColumnName((string?)cell.Attribute("r") ?? string.Empty),
                    cell => CellValue(cell, sharedStrings),
                    StringComparer.OrdinalIgnoreCase);
            var code = EmployeeCodeFormat.NormalizeNew(Value(cells, "A"));
            if (string.IsNullOrWhiteSpace(code))
                continue;

            var thaiName = Value(cells, "C");
            var englishName = Value(cells, "D");
            var (firstNameTh, lastNameTh) = SplitName(thaiName);
            var (firstNameEn, lastNameEn) = SplitName(englishName);
            var currentAddress = Value(cells, "H");
            var idCardAddress = Value(cells, "I");
            result.Add(new EmployeeImportRow(
                rowNumber,
                Path.GetFileName(path),
                code,
                Value(cells, "B"),
                firstNameTh,
                lastNameTh,
                thaiName,
                firstNameEn,
                lastNameEn,
                englishName,
                Value(cells, "E"),
                Value(cells, "F"),
                Value(cells, "G"),
                currentAddress,
                idCardAddress,
                ParseAddress(currentAddress),
                ParseAddress(idCardAddress),
                Value(cells, "J"),
                Value(cells, "K"),
                Value(cells, "L"),
                Value(cells, "M"),
                Value(cells, "N"),
                ParseExcelDate(Value(cells, "O")),
                ParseExcelDate(Value(cells, "P")),
                Value(cells, "Q"),
                Value(cells, "R")));
        }

        return result;
    }

    private static List<EmployeeTaxImportRow> ReadTaxRows(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var archive = new ZipArchive(file, ZipArchiveMode.Read);
        var sharedStrings = ReadSharedStrings(archive);
        var sheetEntry = archive.GetEntry("xl/worksheets/sheet1.xml")
            ?? throw new InvalidOperationException("The first worksheet was not found in Emp2.xlsx.");
        using var stream = sheetEntry.Open();
        var document = XDocument.Load(stream);
        var result = new List<EmployeeTaxImportRow>();

        foreach (var rowElement in document.Descendants(SpreadsheetNs + "row"))
        {
            var rowNumber = (int?)rowElement.Attribute("r") ?? 0;
            if (rowNumber <= 1) continue;
            var cells = rowElement.Elements(SpreadsheetNs + "c").ToDictionary(
                cell => ColumnName((string?)cell.Attribute("r") ?? string.Empty),
                cell => CellValue(cell, sharedStrings), StringComparer.OrdinalIgnoreCase);
            var code = EmployeeCodeFormat.NormalizeNew(Value(cells, "E"));
            if (string.IsNullOrWhiteSpace(code)) continue;

            result.Add(new EmployeeTaxImportRow(
                rowNumber, code, Value(cells, "D"), Value(cells, "H"),
                ParseBooleanChoice(Value(cells, "I"), "\u0E08\u0E14\u0E17\u0E30\u0E40\u0E1A\u0E35\u0E22\u0E19", "\u0E44\u0E21\u0E48\u0E44\u0E14\u0E49\u0E08\u0E14"),
                Value(cells, "J"), Value(cells, "K"), ParseExcelDate(Value(cells, "L")),
                ParseBooleanChoice(Value(cells, "M"), "\u0E21\u0E35\u0E23\u0E32\u0E22\u0E44\u0E14\u0E49", "\u0E44\u0E21\u0E48\u0E21\u0E35\u0E23\u0E32\u0E22\u0E44\u0E14\u0E49"),
                Value(cells, "N"), Value(cells, "O"), Value(cells, "P"),
                ParseInt(Value(cells, "Q")), ParseInt(Value(cells, "R")),
                ParseMoney(Value(cells, "S")), ParseMoney(Value(cells, "T")), ParseMoney(Value(cells, "U")),
                ParseMoney(Value(cells, "V")), Value(cells, "W"), ParseMoney(Value(cells, "X")), Value(cells, "Y"),
                ParseMoney(Value(cells, "Z")), Value(cells, "AA"), ParseMoney(Value(cells, "AB")), Value(cells, "AC")));
        }
        return result;
    }

    private static void ValidatePair(
        IReadOnlyList<EmployeeImportRow> emp1Rows, IReadOnlyList<EmployeeTaxImportRow> emp2Rows)
    {
        if (emp1Rows.Count == 0 || emp2Rows.Count == 0)
            throw new InvalidOperationException("Emp1.xlsx and Emp2.xlsx must both contain employee rows.");
        var duplicate1 = emp1Rows.GroupBy(row => row.EmployeeCode, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        var duplicate2 = emp2Rows.GroupBy(row => row.EmployeeCode, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate1 is not null) throw new InvalidOperationException($"Duplicate employee code in Emp1.xlsx: {duplicate1.Key}");
        if (duplicate2 is not null) throw new InvalidOperationException($"Duplicate employee code in Emp2.xlsx: {duplicate2.Key}");
        var emp1Codes = emp1Rows.Select(row => row.EmployeeCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = emp2Rows.Where(row => !emp1Codes.Contains(row.EmployeeCode)).Select(row => row.EmployeeCode).Take(20).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"Emp2.xlsx contains employee codes missing from Emp1.xlsx: {string.Join(", ", missing)}");
    }

    private static bool NotBlank(string value) => !string.IsNullOrWhiteSpace(value);

    private static AddressParts ParseAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return new(string.Empty, string.Empty, string.Empty, string.Empty);
        const string subdistrictPattern = "(?:^|[\\s,])(?:\u0E15\u0E33\u0E1A\u0E25|\u0E41\u0E02\u0E27\u0E07|\u0E15\\.)\\s*([^\\s,]+)";
        const string districtPattern = "(?:^|[\\s,])(?:\u0E2D\u0E33\u0E40\u0E20\u0E2D|\u0E40\u0E02\u0E15|\u0E2D\\.)\\s*([^\\s,]+)";
        const string provincePattern = "(?:^|[\\s,])(?:\u0E08\u0E31\u0E07\u0E2B\u0E27\u0E31\u0E14|\u0E08\\.)\\s*([^\\s,]+)";
        var subdistrict = Regex.Match(address, subdistrictPattern, RegexOptions.CultureInvariant).Groups[1].Value;
        var district = Regex.Match(address, districtPattern, RegexOptions.CultureInvariant).Groups[1].Value;
        var province = Regex.Match(address, provincePattern, RegexOptions.CultureInvariant).Groups[1].Value;
        var postal = Regex.Match(address, "(?<!\\d)(\\d{5})(?!\\d)", RegexOptions.CultureInvariant).Groups[1].Value;
        return new(province, district, subdistrict, postal);
    }

    private static string AddressKey(string province, string district, string subdistrict) =>
        string.Join('\u001f', NormalizeAddressName(province), NormalizeAddressName(district), NormalizeAddressName(subdistrict));

    private static string NormalizeAddressName(string value) =>
        RemoveAdministrativePrefix(
            Regex.Replace(value ?? string.Empty, "[\\s.\u200B\uFEFF]", string.Empty)
                .Trim().ToUpperInvariant());

    private static string RemoveAdministrativePrefix(string value)
    {
        var prefixes = new[]
        {
            "\u0E08\u0E31\u0E07\u0E2B\u0E27\u0E31\u0E14", // province
            "\u0E2D\u0E33\u0E40\u0E20\u0E2D",             // district
            "\u0E15\u0E33\u0E1A\u0E25",                   // subdistrict
            "\u0E40\u0E02\u0E15",                         // Bangkok district
            "\u0E41\u0E02\u0E27\u0E07"                    // Bangkok subdistrict
        };
        foreach (var prefix in prefixes)
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return value[prefix.Length..];
        return value;
    }

    private static AddressParts ResolveAddress(
        AddressParts parsed, IReadOnlyDictionary<string, AddressMasterEntry> addressMaster)
    {
        if (string.IsNullOrWhiteSpace(parsed.Province) || string.IsNullOrWhiteSpace(parsed.District) ||
            string.IsNullOrWhiteSpace(parsed.Subdistrict))
            return parsed;
        if (!addressMaster.TryGetValue(AddressKey(parsed.Province, parsed.District, parsed.Subdistrict), out var match))
        {
            // Some legacy rows have the district and subdistrict labels reversed.
            // Accept the correction only when the reversed hierarchy exists in Master.
            if (!addressMaster.TryGetValue(AddressKey(parsed.Province, parsed.Subdistrict, parsed.District), out match))
                match = FindSafeFuzzyAddressMatch(parsed, addressMaster.Values);
        }
        // The imported Thailand master does not contain every newer Bangkok
        // subdistrict. Keep the parsed source values when the three components
        // are present; the original free-text address is retained separately.
        if (match is null)
            return new(parsed.Province, parsed.District, parsed.Subdistrict, parsed.PostalCode, true);
        var postalCode = parsed.PostalCode;
        if (!string.IsNullOrWhiteSpace(postalCode) && !match.PostalCodes.Contains(postalCode, StringComparer.OrdinalIgnoreCase))
            postalCode = string.Empty;
        if (string.IsNullOrWhiteSpace(postalCode) && match.PostalCodes.Count == 1)
            postalCode = match.PostalCodes[0];
        return new(match.Province, match.District, match.Subdistrict, postalCode, true);
    }

    private static AddressMasterEntry? FindSafeFuzzyAddressMatch(
        AddressParts parsed, IEnumerable<AddressMasterEntry> entries)
    {
        var province = NormalizeAddressName(parsed.Province);
        var district = NormalizeAddressName(parsed.District);
        var subdistrict = NormalizeAddressName(parsed.Subdistrict);
        var candidates = entries
            .Select(entry => new
            {
                Entry = entry,
                ProvinceDistance = EditDistance(province, NormalizeAddressName(entry.Province)),
                DistrictDistance = EditDistance(district, NormalizeAddressName(entry.District)),
                SubdistrictDistance = EditDistance(subdistrict, NormalizeAddressName(entry.Subdistrict))
            })
            .Where(item => item.ProvinceDistance <= 1 && item.DistrictDistance <= 1 && item.SubdistrictDistance <= 1)
            .OrderBy(item => item.ProvinceDistance + item.DistrictDistance + item.SubdistrictDistance)
            .ToList();
        if (candidates.Count == 0) return null;
        var bestScore = candidates[0].ProvinceDistance + candidates[0].DistrictDistance + candidates[0].SubdistrictDistance;
        var best = candidates.Where(item =>
            item.ProvinceDistance + item.DistrictDistance + item.SubdistrictDistance == bestScore).ToList();
        return best.Count == 1 ? best[0].Entry : null;
    }

    private static async Task<IReadOnlyDictionary<string, AddressMasterEntry>> ReadAddressMaster(
        NpgsqlConnection connection, CancellationToken token)
    {
        const string sql = """
            SELECT province.name_th,district.name_th,subdistrict.name_th,
                   COALESCE(ARRAY_AGG(postal.name_th ORDER BY postal.name_th)
                     FILTER (WHERE postal.id IS NOT NULL),ARRAY[]::varchar[]) postal_codes
            FROM public.system_master_items province
            JOIN public.system_master_items district ON district.category_code='DISTRICT'
             AND district.parent_item_id=province.id AND district.is_active=TRUE
            JOIN public.system_master_items subdistrict ON subdistrict.category_code='SUBDISTRICT'
             AND subdistrict.parent_item_id=district.id AND subdistrict.is_active=TRUE
            LEFT JOIN public.system_master_items postal ON postal.category_code='POSTAL_CODE'
             AND postal.parent_item_id=subdistrict.id AND postal.is_active=TRUE
            WHERE province.category_code='PROVINCE' AND province.is_active=TRUE
            GROUP BY province.name_th,district.name_th,subdistrict.name_th
            """;
        var result = new Dictionary<string, AddressMasterEntry>(StringComparer.OrdinalIgnoreCase);
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var province = reader.GetString(0);
            var district = reader.GetString(1);
            var subdistrict = reader.GetString(2);
            var postalCodes = reader.GetFieldValue<string[]>(3);
            result[AddressKey(province, district, subdistrict)] =
                new(province, district, subdistrict, postalCodes);
        }
        return result;
    }

    private static int ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? Math.Max(0, parsed) : 0;

    private static decimal ParseMoney(string value) =>
        decimal.TryParse(value.Replace(",", string.Empty), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Max(0, parsed) : 0;

    private static bool? ParseBooleanChoice(string value, string truePrefix, string falsePrefix)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var normalized = value.Trim();
        if (normalized.StartsWith(falsePrefix, StringComparison.OrdinalIgnoreCase)) return false;
        if (normalized.StartsWith(truePrefix, StringComparison.OrdinalIgnoreCase)) return true;
        return null;
    }

    private static List<string> ReadSharedStrings(ZipArchive archive)
    {
        var entry = archive.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
            return [];
        using var stream = entry.Open();
        var document = XDocument.Load(stream);
        return document.Descendants(SpreadsheetNs + "si")
            .Select(item => string.Concat(item.Descendants(SpreadsheetNs + "t").Select(text => text.Value)))
            .ToList();
    }

    private static string CellValue(XElement cell, IReadOnlyList<string> sharedStrings)
    {
        var type = (string?)cell.Attribute("t");
        if (type == "inlineStr")
            return string.Concat(cell.Descendants(SpreadsheetNs + "t").Select(text => text.Value)).Trim();
        var raw = cell.Element(SpreadsheetNs + "v")?.Value ?? string.Empty;
        if (type == "s" && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
            return index >= 0 && index < sharedStrings.Count ? sharedStrings[index].Trim() : string.Empty;
        return raw.Trim();
    }

    private static string ColumnName(string reference) =>
        new(reference.TakeWhile(char.IsLetter).ToArray());

    private static string Value(IReadOnlyDictionary<string, string> values, string column) =>
        values.TryGetValue(column, out var value) ? value.Trim() : string.Empty;

    private static (string FirstName, string LastName) SplitName(string fullName)
    {
        var parts = fullName.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length switch
        {
            0 => (string.Empty, string.Empty),
            1 => (parts[0], string.Empty),
            _ => (parts[0], parts[1])
        };
    }

    private static DateOnly? ParseExcelDate(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
            return DateOnly.FromDateTime(DateTime.FromOADate(serial));
        if (DateOnly.TryParse(value, CultureInfo.GetCultureInfo("en-GB"), DateTimeStyles.None, out var date))
            return date;
        return null;
    }

    private static async Task<long?> InsertEmployeeIfMissing(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        EmployeeImportRow row, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO public.employees
                (employee_code, is_active, source_system, source_row)
            VALUES (@code, TRUE, @source_system, @source_row)
            ON CONFLICT (employee_code) DO NOTHING
            RETURNING id
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("code", row.EmployeeCode);
        command.Parameters.AddWithValue("source_system", row.SourceSystem);
        command.Parameters.AddWithValue("source_row", row.SourceRow);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is long id ? id : null;
    }

    private static async Task UpsertBasicInfo(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long employeeId, EmployeeImportRow row, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO public.employee_basic_info
                (employee_id, title, first_name_th, last_name_th, full_name_th,
                 first_name_en, last_name_en, full_name_en, nickname, email_alias,
                 personal_mobile, home_phone)
            VALUES
                (@id, @title, @first_th, @last_th, @full_th,
                 @first_en, @last_en, @full_en, @nickname, @email_alias,
                 @personal_mobile, @home_phone)
            ON CONFLICT (employee_id) DO UPDATE SET
                title = COALESCE(EXCLUDED.title, employee_basic_info.title),
                first_name_th = COALESCE(EXCLUDED.first_name_th, employee_basic_info.first_name_th),
                last_name_th = COALESCE(EXCLUDED.last_name_th, employee_basic_info.last_name_th),
                full_name_th = COALESCE(EXCLUDED.full_name_th, employee_basic_info.full_name_th),
                first_name_en = COALESCE(EXCLUDED.first_name_en, employee_basic_info.first_name_en),
                last_name_en = COALESCE(EXCLUDED.last_name_en, employee_basic_info.last_name_en),
                full_name_en = COALESCE(EXCLUDED.full_name_en, employee_basic_info.full_name_en),
                nickname = COALESCE(EXCLUDED.nickname, employee_basic_info.nickname),
                email_alias = COALESCE(EXCLUDED.email_alias, employee_basic_info.email_alias),
                personal_mobile = COALESCE(EXCLUDED.personal_mobile, employee_basic_info.personal_mobile),
                home_phone = COALESCE(EXCLUDED.home_phone, employee_basic_info.home_phone)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        AddNullable(command, "title", row.Title);
        AddNullable(command, "first_th", row.FirstNameTh);
        AddNullable(command, "last_th", row.LastNameTh);
        AddNullable(command, "full_th", row.FullNameTh);
        AddNullable(command, "first_en", row.FirstNameEn);
        AddNullable(command, "last_en", row.LastNameEn);
        AddNullable(command, "full_en", row.FullNameEn);
        AddNullable(command, "nickname", row.Nickname);
        AddNullable(command, "email_alias", row.EmailAlias);
        AddNullable(command, "personal_mobile", row.PersonalMobile);
        AddNullable(command, "home_phone", row.HomePhone);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertPersonalInfo(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long employeeId, EmployeeImportRow row, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO public.employee_personal_info
                (employee_id, birth_date, current_address, id_card_address,
                 residence_province,residence_district,residence_subdistrict,residence_postal_code,
                 id_card_province,id_card_district,id_card_subdistrict,id_card_postal_code)
            VALUES (@id, @birth_date, @current_address, @id_card_address,
                    @residence_province,@residence_district,@residence_subdistrict,@residence_postal_code,
                    @id_card_province,@id_card_district,@id_card_subdistrict,@id_card_postal_code)
            ON CONFLICT (employee_id) DO UPDATE SET
                birth_date = COALESCE(EXCLUDED.birth_date, employee_personal_info.birth_date),
                current_address = COALESCE(EXCLUDED.current_address, employee_personal_info.current_address),
                id_card_address = COALESCE(EXCLUDED.id_card_address, employee_personal_info.id_card_address),
                residence_province = COALESCE(EXCLUDED.residence_province, employee_personal_info.residence_province),
                residence_district = COALESCE(EXCLUDED.residence_district, employee_personal_info.residence_district),
                residence_subdistrict = COALESCE(EXCLUDED.residence_subdistrict, employee_personal_info.residence_subdistrict),
                residence_postal_code = COALESCE(EXCLUDED.residence_postal_code, employee_personal_info.residence_postal_code),
                id_card_province = COALESCE(EXCLUDED.id_card_province, employee_personal_info.id_card_province),
                id_card_district = COALESCE(EXCLUDED.id_card_district, employee_personal_info.id_card_district),
                id_card_subdistrict = COALESCE(EXCLUDED.id_card_subdistrict, employee_personal_info.id_card_subdistrict),
                id_card_postal_code = COALESCE(EXCLUDED.id_card_postal_code, employee_personal_info.id_card_postal_code)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        AddNullable(command, "birth_date", row.BirthDate);
        AddNullable(command, "current_address", row.CurrentAddress);
        AddNullable(command, "id_card_address", row.IdCardAddress);
        AddNullable(command, "residence_province", row.CurrentAddressParts.IsValidated ? row.CurrentAddressParts.Province : string.Empty);
        AddNullable(command, "residence_district", row.CurrentAddressParts.IsValidated ? row.CurrentAddressParts.District : string.Empty);
        AddNullable(command, "residence_subdistrict", row.CurrentAddressParts.IsValidated ? row.CurrentAddressParts.Subdistrict : string.Empty);
        AddNullable(command, "residence_postal_code", row.CurrentAddressParts.IsValidated ? row.CurrentAddressParts.PostalCode : string.Empty);
        AddNullable(command, "id_card_province", row.IdCardAddressParts.IsValidated ? row.IdCardAddressParts.Province : string.Empty);
        AddNullable(command, "id_card_district", row.IdCardAddressParts.IsValidated ? row.IdCardAddressParts.District : string.Empty);
        AddNullable(command, "id_card_subdistrict", row.IdCardAddressParts.IsValidated ? row.IdCardAddressParts.Subdistrict : string.Empty);
        AddNullable(command, "id_card_postal_code", row.IdCardAddressParts.IsValidated ? row.IdCardAddressParts.PostalCode : string.Empty);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task UpsertCompanyInfo(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long employeeId, EmployeeImportRow row, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO public.employee_company_info
                (employee_id, company_code, business_unit, department,
                 position_name, supervisor_name, leave_approver_name,
                 internal_extension, start_date, employee_status)
            VALUES
                (@id, @company_code, @business_unit, @department,
                 @position, @supervisor, @supervisor,
                 @extension, @start_date, 'พนักงาน')
            ON CONFLICT (employee_id) DO UPDATE SET
                company_code = COALESCE(EXCLUDED.company_code, employee_company_info.company_code),
                business_unit = COALESCE(EXCLUDED.business_unit, employee_company_info.business_unit),
                department = COALESCE(EXCLUDED.department, employee_company_info.department),
                position_name = COALESCE(EXCLUDED.position_name, employee_company_info.position_name),
                supervisor_name = COALESCE(EXCLUDED.supervisor_name, employee_company_info.supervisor_name),
                leave_approver_name = COALESCE(EXCLUDED.leave_approver_name, employee_company_info.leave_approver_name),
                internal_extension = COALESCE(EXCLUDED.internal_extension, employee_company_info.internal_extension),
                start_date = COALESCE(EXCLUDED.start_date, employee_company_info.start_date),
                employee_status = COALESCE(EXCLUDED.employee_status, employee_company_info.employee_status)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        AddNullable(command, "company_code", row.CompanyCode);
        AddNullable(command, "business_unit", row.BusinessUnit);
        AddNullable(command, "department", row.Department);
        AddNullable(command, "position", row.Position);
        AddNullable(command, "supervisor", row.SupervisorName);
        AddNullable(command, "extension", row.InternalExtension);
        AddNullable(command, "start_date", row.StartDate);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task EnsureEmptyFamilyRow(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long employeeId, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO public.employee_family_info (employee_id)
            VALUES (@id) ON CONFLICT (employee_id) DO NOTHING;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ReadExistingCodes(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<EmployeeImportRow> rows, CancellationToken token)
    {
        var sourceCodes = rows.Select(row => row.EmployeeCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = new NpgsqlCommand("SELECT employee_code FROM public.employees", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
        {
            var normalized = EmployeeCodeFormat.NormalizeNew(reader.GetString(0));
            if (sourceCodes.Contains(normalized)) existing.Add(normalized);
        }
        return existing;
    }

    private static async Task<long> UpsertEmployee(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        EmployeeImportRow row, CancellationToken token)
    {
        await using (var find = new NpgsqlCommand("""
            SELECT id FROM public.employees
            WHERE CASE WHEN employee_code ~ '^[0-9]+$' AND LENGTH(employee_code)<6
                       THEN LPAD(employee_code,6,'0') ELSE employee_code END=@code
            ORDER BY id LIMIT 1
            """, connection, transaction))
        {
            find.Parameters.AddWithValue("code", row.EmployeeCode);
            var found = await find.ExecuteScalarAsync(token);
            if (found is long id)
            {
                await using var update = new NpgsqlCommand("""
                    UPDATE public.employees SET is_active=TRUE,source_system=@source,source_row=@row
                    WHERE id=@id
                    """, connection, transaction);
                update.Parameters.AddWithValue("id", id);
                update.Parameters.AddWithValue("source", row.SourceSystem);
                update.Parameters.AddWithValue("row", row.SourceRow);
                await update.ExecuteNonQueryAsync(token);
                return id;
            }
        }

        await using var insert = new NpgsqlCommand("""
            INSERT INTO public.employees(employee_code,is_active,source_system,source_row)
            VALUES(@code,TRUE,@source,@row) RETURNING id
            """, connection, transaction);
        insert.Parameters.AddWithValue("code", row.EmployeeCode);
        insert.Parameters.AddWithValue("source", row.SourceSystem);
        insert.Parameters.AddWithValue("row", row.SourceRow);
        return (long)(await insert.ExecuteScalarAsync(token)
            ?? throw new InvalidOperationException($"Could not create employee {row.EmployeeCode}."));
    }

    private static async Task<long> FindEmployeeId(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string code, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT id FROM public.employees
            WHERE CASE WHEN employee_code ~ '^[0-9]+$' AND LENGTH(employee_code)<6
                       THEN LPAD(employee_code,6,'0') ELSE employee_code END=@code
            ORDER BY id LIMIT 1
            """, connection, transaction);
        command.Parameters.AddWithValue("code", code);
        return (long)(await command.ExecuteScalarAsync(token)
            ?? throw new InvalidOperationException($"Employee {code} was not found after upsert."));
    }

    private static async Task EnsureEmptyAccountingRow(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long employeeId, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.employee_accounting_info(employee_id) VALUES(@id)
            ON CONFLICT(employee_id) DO NOTHING
            """, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task UpsertMasters(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        IReadOnlyList<EmployeeImportRow> rows, CancellationToken token)
    {
        foreach (var value in rows.Select(row => row.CompanyCode).Where(NotBlank).Distinct(StringComparer.OrdinalIgnoreCase))
            await UpsertMaster(connection, transaction, "COMPANY", value, null, token);
        foreach (var value in rows.Select(row => row.Title).Where(NotBlank).Distinct(StringComparer.OrdinalIgnoreCase))
            await UpsertMaster(connection, transaction, "TITLE", value, null, token);

        foreach (var group in rows.Where(row => NotBlank(row.BusinessUnit))
                     .GroupBy(row => row.BusinessUnit, StringComparer.OrdinalIgnoreCase))
        {
            var buId = await UpsertMaster(connection, transaction, "BUSINESS_UNIT", group.Key, null, token);
            foreach (var departmentGroup in group.Where(row => NotBlank(row.Department))
                         .GroupBy(row => row.Department, StringComparer.OrdinalIgnoreCase))
            {
                var departmentId = await UpsertMaster(connection, transaction, "DEPARTMENT", departmentGroup.Key, buId, token);
                foreach (var position in departmentGroup.Select(row => row.Position).Where(NotBlank)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                    await UpsertMaster(connection, transaction, "POSITION", position, departmentId, token);
            }
        }
    }

    private static async Task<long> UpsertMaster(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string category, string value, long? parentId, CancellationToken token)
    {
        const string sql = """
            INSERT INTO public.system_master_items
                (category_code,parent_item_id,item_code,name_th,name_en,is_active)
            VALUES(@category,@parent,@value,@value,@value,TRUE)
            ON CONFLICT (category_code,(COALESCE(parent_item_id,0)),item_code)
            DO UPDATE SET name_th=EXCLUDED.name_th,name_en=EXCLUDED.name_en,is_active=TRUE
            RETURNING id
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("category", category);
        command.Parameters.Add(new NpgsqlParameter<long?>("parent", parentId));
        command.Parameters.AddWithValue("value", value.Trim());
        return (long)(await command.ExecuteScalarAsync(token) ?? throw new InvalidOperationException("Master upsert failed."));
    }

    private static async Task ResolveSupervisorReferences(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            WITH unique_names AS
            (
                SELECT LOWER(BTRIM(name_value)) name_key,MIN(employee_code) employee_code
                FROM
                (
                    SELECT employee.employee_code,basic.full_name_en name_value
                    FROM public.employees employee JOIN public.employee_basic_info basic ON basic.employee_id=employee.id
                    UNION ALL
                    SELECT employee.employee_code,basic.full_name_th
                    FROM public.employees employee JOIN public.employee_basic_info basic ON basic.employee_id=employee.id
                ) names
                WHERE COALESCE(BTRIM(name_value),'')<>''
                GROUP BY LOWER(BTRIM(name_value)) HAVING COUNT(*)=1
            )
            UPDATE public.employee_company_info company
            SET supervisor_employee_id=manager.employee_code,
                leave_approver_employee_id=manager.employee_code
            FROM unique_names manager
            WHERE LOWER(BTRIM(company.supervisor_name))=manager.name_key
            """, connection, transaction);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task UpsertFamilyInfo(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long employeeId, EmployeeTaxImportRow row, CancellationToken token)
    {
        const string sql = """
            INSERT INTO public.employee_family_info
                (employee_id,marital_status,is_marriage_registered,marriage_registration_district,
                 spouse_name,marriage_date,spouse_has_income,spouse_taxpayer_identification_number,
                 spouse_national_id,uneducated_child_count,studying_child_count,life_insurance_amount)
            VALUES(@id,@marital,@registered,@district,@spouse,@marriage_date,@income,@taxpayer,
                   @national_id,@uneducated,@studying,@life_insurance)
            ON CONFLICT(employee_id) DO UPDATE SET
                marital_status=COALESCE(EXCLUDED.marital_status,employee_family_info.marital_status),
                is_marriage_registered=COALESCE(EXCLUDED.is_marriage_registered,employee_family_info.is_marriage_registered),
                marriage_registration_district=COALESCE(EXCLUDED.marriage_registration_district,employee_family_info.marriage_registration_district),
                spouse_name=COALESCE(EXCLUDED.spouse_name,employee_family_info.spouse_name),
                marriage_date=COALESCE(EXCLUDED.marriage_date,employee_family_info.marriage_date),
                spouse_has_income=COALESCE(EXCLUDED.spouse_has_income,employee_family_info.spouse_has_income),
                spouse_taxpayer_identification_number=COALESCE(EXCLUDED.spouse_taxpayer_identification_number,employee_family_info.spouse_taxpayer_identification_number),
                spouse_national_id=COALESCE(EXCLUDED.spouse_national_id,employee_family_info.spouse_national_id),
                uneducated_child_count=EXCLUDED.uneducated_child_count,
                studying_child_count=EXCLUDED.studying_child_count,
                life_insurance_amount=EXCLUDED.life_insurance_amount
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        AddNullable(command, "marital", row.MaritalStatus); AddNullable(command, "registered", row.IsMarriageRegistered);
        AddNullable(command, "district", row.MarriageRegistrationDistrict); AddNullable(command, "spouse", row.SpouseName);
        AddNullable(command, "marriage_date", row.MarriageDate); AddNullable(command, "income", row.SpouseHasIncome);
        AddNullable(command, "taxpayer", row.SpouseTaxpayerId); AddNullable(command, "national_id", row.SpouseNationalId);
        command.Parameters.AddWithValue("uneducated", row.UneducatedChildCount);
        command.Parameters.AddWithValue("studying", row.StudyingChildCount);
        command.Parameters.AddWithValue("life_insurance", row.LifeInsuranceAmount);
        await command.ExecuteNonQueryAsync(token);

        await using var statusCommand = new NpgsqlCommand("""
            UPDATE public.employee_company_info SET employee_status=@status WHERE employee_id=@id;
            UPDATE public.employees SET is_active=@active WHERE id=@id;
            """, connection, transaction);
        statusCommand.Parameters.AddWithValue("id", employeeId);
        AddNullable(statusCommand, "status", row.EmploymentStatus);
        statusCommand.Parameters.AddWithValue("active", IsWorkingStatus(row.EmploymentStatus));
        await statusCommand.ExecuteNonQueryAsync(token);
    }

    private static bool IsWorkingStatus(string status) =>
        string.IsNullOrWhiteSpace(status) || status.Contains("Work", StringComparison.OrdinalIgnoreCase) || status.StartsWith("1", StringComparison.OrdinalIgnoreCase);

    private static async Task UpsertTaxDeclaration(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        long employeeId, EmployeeTaxImportRow row, short taxYear, CancellationToken token)
    {
        const string sql = """
            INSERT INTO public.employee_tax_deduction_declarations
                (employee_id,tax_year,status,marital_status,is_marriage_registered,spouse_name,
                 spouse_has_income,spouse_national_id,child_count,life_insurance_amount,
                 supports_father,supports_mother,supports_spouse_father,supports_spouse_mother,
                 marriage_registration_district,spouse_taxpayer_identification_number,tax_filing_district,
                 uneducated_child_count,studying_child_count,loan_interest_amount,housing_loan_interest_amount,
                 father_deduction_amount,father_national_id,mother_deduction_amount,mother_national_id,
                 spouse_father_deduction_amount,spouse_father_national_id,
                 spouse_mother_deduction_amount,spouse_mother_national_id,created_by,updated_by)
            VALUES(@id,@year,'DRAFT',@marital,@registered,@spouse,@income,@spouse_national_id,
                   @children,@life_insurance,@supports_father,@supports_mother,@supports_spouse_father,@supports_spouse_mother,
                   @district,@spouse_taxpayer,@tax_district,@uneducated,@studying,@loan,@housing_loan,
                   @father_amount,@father_id,@mother_amount,@mother_id,@spouse_father_amount,@spouse_father_id,
                   @spouse_mother_amount,@spouse_mother_id,'EMPLOYEE_PAIR_IMPORT','EMPLOYEE_PAIR_IMPORT')
            ON CONFLICT(employee_id,tax_year) DO UPDATE SET
                marital_status=COALESCE(EXCLUDED.marital_status,employee_tax_deduction_declarations.marital_status),
                is_marriage_registered=COALESCE(EXCLUDED.is_marriage_registered,employee_tax_deduction_declarations.is_marriage_registered),
                spouse_name=COALESCE(EXCLUDED.spouse_name,employee_tax_deduction_declarations.spouse_name),
                spouse_has_income=COALESCE(EXCLUDED.spouse_has_income,employee_tax_deduction_declarations.spouse_has_income),
                spouse_national_id=COALESCE(EXCLUDED.spouse_national_id,employee_tax_deduction_declarations.spouse_national_id),
                child_count=EXCLUDED.child_count,life_insurance_amount=EXCLUDED.life_insurance_amount,
                supports_father=EXCLUDED.supports_father,supports_mother=EXCLUDED.supports_mother,
                supports_spouse_father=EXCLUDED.supports_spouse_father,supports_spouse_mother=EXCLUDED.supports_spouse_mother,
                marriage_registration_district=COALESCE(EXCLUDED.marriage_registration_district,employee_tax_deduction_declarations.marriage_registration_district),
                spouse_taxpayer_identification_number=COALESCE(EXCLUDED.spouse_taxpayer_identification_number,employee_tax_deduction_declarations.spouse_taxpayer_identification_number),
                tax_filing_district=COALESCE(EXCLUDED.tax_filing_district,employee_tax_deduction_declarations.tax_filing_district),
                uneducated_child_count=EXCLUDED.uneducated_child_count,studying_child_count=EXCLUDED.studying_child_count,
                loan_interest_amount=EXCLUDED.loan_interest_amount,housing_loan_interest_amount=EXCLUDED.housing_loan_interest_amount,
                father_deduction_amount=EXCLUDED.father_deduction_amount,father_national_id=COALESCE(EXCLUDED.father_national_id,employee_tax_deduction_declarations.father_national_id),
                mother_deduction_amount=EXCLUDED.mother_deduction_amount,mother_national_id=COALESCE(EXCLUDED.mother_national_id,employee_tax_deduction_declarations.mother_national_id),
                spouse_father_deduction_amount=EXCLUDED.spouse_father_deduction_amount,spouse_father_national_id=COALESCE(EXCLUDED.spouse_father_national_id,employee_tax_deduction_declarations.spouse_father_national_id),
                spouse_mother_deduction_amount=EXCLUDED.spouse_mother_deduction_amount,spouse_mother_national_id=COALESCE(EXCLUDED.spouse_mother_national_id,employee_tax_deduction_declarations.spouse_mother_national_id),
                updated_by='EMPLOYEE_PAIR_IMPORT',updated_at=CURRENT_TIMESTAMP
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId); command.Parameters.AddWithValue("year", taxYear);
        AddNullable(command, "marital", row.MaritalStatus); AddNullable(command, "registered", row.IsMarriageRegistered);
        AddNullable(command, "spouse", row.SpouseName); AddNullable(command, "income", row.SpouseHasIncome);
        AddNullable(command, "spouse_national_id", row.SpouseNationalId);
        command.Parameters.AddWithValue("children", row.UneducatedChildCount + row.StudyingChildCount);
        command.Parameters.AddWithValue("life_insurance", row.LifeInsuranceAmount);
        command.Parameters.AddWithValue("supports_father", row.FatherDeductionAmount > 0);
        command.Parameters.AddWithValue("supports_mother", row.MotherDeductionAmount > 0);
        command.Parameters.AddWithValue("supports_spouse_father", row.SpouseFatherDeductionAmount > 0);
        command.Parameters.AddWithValue("supports_spouse_mother", row.SpouseMotherDeductionAmount > 0);
        AddNullable(command, "district", row.MarriageRegistrationDistrict); AddNullable(command, "spouse_taxpayer", row.SpouseTaxpayerId);
        AddNullable(command, "tax_district", row.TaxFilingDistrict);
        command.Parameters.AddWithValue("uneducated", row.UneducatedChildCount); command.Parameters.AddWithValue("studying", row.StudyingChildCount);
        command.Parameters.AddWithValue("loan", row.LoanInterestAmount); command.Parameters.AddWithValue("housing_loan", row.HousingLoanInterestAmount);
        command.Parameters.AddWithValue("father_amount", row.FatherDeductionAmount); AddNullable(command, "father_id", row.FatherNationalId);
        command.Parameters.AddWithValue("mother_amount", row.MotherDeductionAmount); AddNullable(command, "mother_id", row.MotherNationalId);
        command.Parameters.AddWithValue("spouse_father_amount", row.SpouseFatherDeductionAmount); AddNullable(command, "spouse_father_id", row.SpouseFatherNationalId);
        command.Parameters.AddWithValue("spouse_mother_amount", row.SpouseMotherDeductionAmount); AddNullable(command, "spouse_mother_id", row.SpouseMotherNationalId);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task EnsureDefaultWorkSchedule(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        string employeeCode, DateOnly effectiveFrom, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.employee_work_schedule_assignments(employee_id,master_item_id,effective_from)
            SELECT employee.id,master.id,@effective_from
            FROM public.employees employee
            JOIN public.system_master_items master ON master.category_code='WORK_SCHEDULE'
             AND UPPER(master.item_code)='MON_FRI_0900_1800'
            WHERE CASE WHEN employee.employee_code ~ '^[0-9]+$' AND LENGTH(employee.employee_code)<6
                       THEN LPAD(employee.employee_code,6,'0') ELSE employee.employee_code END=@code
            ON CONFLICT(employee_id,effective_from) DO UPDATE SET master_item_id=EXCLUDED.master_item_id
            """, connection, transaction);
        command.Parameters.AddWithValue("code", employeeCode);
        command.Parameters.AddWithValue("effective_from", effectiveFrom);
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<int> CountLinkedSupervisors(NpgsqlConnection connection, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT COUNT(*) FROM public.employee_company_info
            WHERE COALESCE(BTRIM(supervisor_employee_id),'')<>''
            """, connection);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
    }

    private static void AddNullable(NpgsqlCommand command, string name, string value) =>
        command.Parameters.Add(new NpgsqlParameter<string?>(name,
            string.IsNullOrWhiteSpace(value) ? null : value.Trim()));

    private static void AddNullable(NpgsqlCommand command, string name, DateOnly? value) =>
        command.Parameters.Add(new NpgsqlParameter<DateOnly?>(name, value));

    private static void AddNullable(NpgsqlCommand command, string name, bool? value) =>
        command.Parameters.Add(new NpgsqlParameter<bool?>(name, value));

    private sealed record EmployeeImportRow(
        int SourceRow,
        string SourceSystem,
        string EmployeeCode,
        string Title,
        string FirstNameTh,
        string LastNameTh,
        string FullNameTh,
        string FirstNameEn,
        string LastNameEn,
        string FullNameEn,
        string EmailAlias,
        string InternalExtension,
        string Nickname,
        string CurrentAddress,
        string IdCardAddress,
        AddressParts CurrentAddressParts,
        AddressParts IdCardAddressParts,
        string HomePhone,
        string PersonalMobile,
        string Position,
        string SupervisorName,
        string Department,
        DateOnly? StartDate,
        DateOnly? BirthDate,
        string CompanyCode,
        string BusinessUnit);

    private sealed record AddressParts(
        string Province,
        string District,
        string Subdistrict,
        string PostalCode,
        bool IsValidated = false)
    {
        internal bool IsStructured => IsValidated &&
            !string.IsNullOrWhiteSpace(Province) &&
            !string.IsNullOrWhiteSpace(District) &&
            !string.IsNullOrWhiteSpace(Subdistrict);
    }

    private sealed record AddressMasterEntry(
        string Province,
        string District,
        string Subdistrict,
        IReadOnlyList<string> PostalCodes);

    private sealed record EmployeeTaxImportRow(
        int SourceRow,
        string EmployeeCode,
        string EmploymentStatus,
        string MaritalStatus,
        bool? IsMarriageRegistered,
        string MarriageRegistrationDistrict,
        string SpouseName,
        DateOnly? MarriageDate,
        bool? SpouseHasIncome,
        string SpouseTaxpayerId,
        string SpouseNationalId,
        string TaxFilingDistrict,
        int UneducatedChildCount,
        int StudyingChildCount,
        decimal LifeInsuranceAmount,
        decimal LoanInterestAmount,
        decimal HousingLoanInterestAmount,
        decimal FatherDeductionAmount,
        string FatherNationalId,
        decimal MotherDeductionAmount,
        string MotherNationalId,
        decimal SpouseFatherDeductionAmount,
        string SpouseFatherNationalId,
        decimal SpouseMotherDeductionAmount,
        string SpouseMotherNationalId);
}
