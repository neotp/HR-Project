using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExcelDataReader;
using HrProject.Shared.Models;
using Npgsql;
using NpgsqlTypes;

internal static class JobApplicationImporter
{
    private const string SourceSystem = "JOB_APPLICATION";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal sealed record ImportResult(int TotalRows, int Inserted, int Skipped, int Invalid, int Updated = 0);

    internal static async Task<ImportResult> ImportAsync(
        string connectionString,
        string filePath,
        bool dryRun = false,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("ไม่พบไฟล์ Job Application", filePath);

        var rows = ReadRows(filePath);
        if (rows.Count == 0)
            throw new InvalidOperationException("ไฟล์ Job Application ไม่มีข้อมูลสำหรับนำเข้า");
        if (dryRun)
            return new ImportResult(rows.Count, 0, 0, 0);

        await using var dataSource = NpgsqlDataSource.Create(connectionString);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // Keep imports from choosing the same unused source reference concurrently.
            await using (var importLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(4826, 1)", connection, transaction))
                await importLock.ExecuteNonQueryAsync(cancellationToken);

            var inserted = 0;
            var updated = 0;
            var skipped = 0;
            foreach (var row in rows)
            {
                var result = await InsertIfMissing(connection, transaction, row, cancellationToken);
                if (result == "INSERT") inserted++;
                else if (result == "UPDATE") updated++;
                else skipped++;
            }

            await transaction.CommitAsync(cancellationToken);
            return new ImportResult(rows.Count, inserted, skipped, 0, updated);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    internal static List<ImportRow> ReadRows(string filePath)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var input = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelReaderFactory.CreateReader(input, new ExcelReaderConfiguration
        {
            FallbackEncoding = Encoding.GetEncoding(874),
            LeaveOpen = false
        });

        if (!reader.Read())
            return [];

        var headers = Enumerable.Range(0, reader.FieldCount)
            .Select(index => (Name: NormalizeHeader(Value(reader, index)), Index: index))
            .Where(header => !string.IsNullOrWhiteSpace(header.Name))
            .GroupBy(header => header.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Index, StringComparer.OrdinalIgnoreCase);
        EnsureRequiredHeaders(headers, ["Name Thai", "Name Eng", "เลขที่ใบสมัคร", "URL"]);

        var rows = new List<ImportRow>();
        var rowNumber = 1;
        while (reader.Read())
        {
            rowNumber++;
            var sourceReferenceId = Cell(reader, headers, "เลขที่ใบสมัคร");
            var thaiFullName = Cell(reader, headers, "Name Thai");
            var englishFullName = Cell(reader, headers, "Name Eng");
            var recruitUrl = NormalizeRecruitUrl(Cell(reader, headers, "URL"), rowNumber);
            if (string.IsNullOrWhiteSpace(sourceReferenceId) &&
                string.IsNullOrWhiteSpace(thaiFullName) &&
                string.IsNullOrWhiteSpace(englishFullName) && recruitUrl is null)
                continue;

            var (title, firstName, lastName) = SplitThaiName(thaiFullName);
            var employee = new Employee
            {
                EmployeeCode = string.Empty,
                Title = title,
                FirstName = firstName,
                LastName = lastName,
                ThaiFullName = thaiFullName,
                EnglishFullName = englishFullName,
                Nickname = Cell(reader, headers, "ชื่อเล่น"),
                CurrentAddress = Cell(reader, headers, "ที่อยู่ปัจจุบัน"),
                NationalId = Cell(reader, headers, "เลขบัตรประชาชน"),
                BirthDate = Date(reader, headers, "วันเกิด"),
                StartDate = Date(reader, headers, "วันเริ่มงาน") ?? default,
                Position = Cell(reader, headers, "ตำแหน่ง"),
                Department = Cell(reader, headers, "แผนก"),
                MaritalStatus = Cell(reader, headers, "สถานภาพ"),
                EmergencyContactName = Cell(reader, headers, "ผู้ติดต่อฉุกเฉิน"),
                EmergencyContactAddress = Cell(reader, headers, "ที่อยู่ผู้ติดต่อ"),
                EmergencyContactPhone = NormalizePhone(Cell(reader, headers, "โทรผู้ติดต่อ")),
                EmployeeStatus = "พนักงาน"
            };

            var payload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["sourceFile"] = Path.GetFileName(filePath),
                ["sourceRow"] = rowNumber
            };
            foreach (var header in headers)
                payload[header.Key] = RawValue(reader, header.Value);

            rows.Add(new ImportRow(
                string.IsNullOrWhiteSpace(sourceReferenceId)
                    ? MissingApplicationReference(recruitUrl, payload)
                    : sourceReferenceId.Trim(),
                employee,
                JsonSerializer.Serialize(payload, JsonOptions),
                recruitUrl));
        }

        return rows;
    }

    private static string MissingApplicationReference(string? recruitUrl, Dictionary<string, object?> payload)
    {
        // Use the document URL when available. Exclude file and row metadata so
        // cumulative exports can move an application without importing it twice.
        var identity = recruitUrl is not null
            ? "url:" + recruitUrl
            : "data:" + JsonSerializer.Serialize(payload
                .Where(field => field.Key is not ("sourceFile" or "sourceRow"))
                .OrderBy(field => field.Key, StringComparer.Ordinal), JsonOptions);
        return "NO-APPLICATION-NUMBER:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    private static async Task<string> InsertIfMissing(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ImportRow row,
        CancellationToken cancellationToken)
    {
        var validation = ValidationMessage(row.Employee);
        var nationalId = string.Concat(row.Employee.NationalId.Where(character => !char.IsWhiteSpace(character) && character != '-'));
        var personReferenceId = nationalId.Length == 13 && nationalId.All(char.IsAsciiDigit)
            ? "JOB-APPLICANT:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{row.SourceReferenceId}:{nationalId}")))
            : null;
        const string sql = """
            WITH source_reference AS (
                SELECT CASE WHEN @person_reference_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM public.pre_employees existing
                    CROSS JOIN LATERAL (
                        SELECT regexp_replace(COALESCE(NULLIF(BTRIM(existing.source_payload ->> 'เลขบัตรประชาชน'), ''),
                            existing.employee_data ->> 'nationalId', ''), '[[:space:]-]', '', 'g') AS national_id
                    ) identity
                    WHERE existing.source_system = @source_system
                      AND (existing.source_reference_id = @person_reference_id
                           OR (existing.source_reference_id = @source_reference_id
                               AND identity.national_id ~ '^[0-9]{13}$' AND identity.national_id <> @national_id))
                ) THEN @person_reference_id ELSE @source_reference_id END AS id
            )
            INSERT INTO public.pre_employees
                (source_system, source_reference_id, source_payload, employee_code, title,
                 first_name_th, last_name_th, full_name_en, nickname, email_address,
                 personal_mobile, company_name, business_unit, department, position_name,
                 start_date, supervisor_name, leave_approver_name, employment_type,
                 work_location, status, validation_message, imported_by, imported_by_name,
                 imported_at, created_by, created_by_name, employee_data, recruit_url)
            SELECT @source_system, source_reference.id, @source_payload, NULL, @title,
                 @first_name, @last_name, @full_name_en, @nickname, NULL,
                 NULL, NULL, NULL, @department, @position,
                 @start_date, NULL, NULL, NULL,
                 NULL, 'INCOMPLETE', @validation, 'SYSTEM', 'Job Application Import',
                 CURRENT_TIMESTAMP, 'SYSTEM', 'Job Application Import', @employee_data, @recruit_url
            FROM source_reference
            WHERE EXISTS (
                SELECT FROM public.pre_employees existing
                WHERE existing.source_system = @source_system AND existing.source_reference_id = source_reference.id
            ) OR NOT EXISTS (
                SELECT FROM public.employee_personal_info personal
                JOIN public.employees employee ON employee.id = personal.employee_id AND employee.is_active
                LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
                WHERE regexp_replace(@national_id, '[[:space:]-]', '', 'g') ~ '^[0-9]{13}$'
                  AND regexp_replace(personal.national_id, '[[:space:]-]', '', 'g') =
                      regexp_replace(@national_id, '[[:space:]-]', '', 'g')
                  AND btrim(company.employee_status) IS DISTINCT FROM @resigned_status
            )
            ON CONFLICT (source_system, source_reference_id)
                WHERE source_system IS NOT NULL AND source_reference_id IS NOT NULL
            DO UPDATE SET recruit_url=EXCLUDED.recruit_url,
                source_payload=COALESCE(pre_employees.source_payload,'{}'::jsonb)
                    || jsonb_build_object('URL',EXCLUDED.recruit_url)
            WHERE NULLIF(BTRIM(pre_employees.recruit_url),'') IS NULL AND EXCLUDED.recruit_url IS NOT NULL
            RETURNING id,(xmax=0),created_employee_id
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddText(command, "source_system", SourceSystem);
        AddText(command, "source_reference_id", row.SourceReferenceId);
        AddText(command, "person_reference_id", personReferenceId);
        AddText(command, "national_id", nationalId);
        AddText(command, "resigned_status", EmployeeStatusValues.Resigned);
        command.Parameters.Add("source_payload", NpgsqlDbType.Jsonb).Value = row.SourcePayload;
        AddText(command, "title", row.Employee.Title);
        AddText(command, "first_name", row.Employee.FirstName);
        AddText(command, "last_name", row.Employee.LastName);
        AddText(command, "full_name_en", row.Employee.EnglishFullName);
        AddText(command, "nickname", row.Employee.Nickname);
        AddText(command, "department", row.Employee.Department);
        AddText(command, "position", row.Employee.Position);
        AddDate(command, "start_date", row.Employee.StartDate == default ? null : row.Employee.StartDate);
        AddText(command, "validation", validation);
        command.Parameters.Add("employee_data", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(row.Employee, JsonOptions);
        AddText(command, "recruit_url", row.RecruitUrl);
        bool inserted;long? employeeId;
        await using (var reader=await command.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken)) return "SKIP";
            inserted=reader.GetBoolean(1);
            employeeId=reader.IsDBNull(2)?null:reader.GetInt64(2);
        }
        if(employeeId.HasValue && row.RecruitUrl is not null)
        {
            await using var link=new NpgsqlCommand("""
                INSERT INTO public.employee_recruit_document_links(employee_id,link_url,added_by,added_by_name)
                VALUES(@id,@url,'SYSTEM','Job Application Import')
                ON CONFLICT(employee_id,LOWER(link_url)) WHERE is_active=TRUE DO NOTHING
                """,connection,transaction);
            link.Parameters.AddWithValue("id",employeeId.Value);
            link.Parameters.AddWithValue("url",row.RecruitUrl);
            await link.ExecuteNonQueryAsync(cancellationToken);
        }
        return inserted?"INSERT":"UPDATE";
    }

    private static string ValidationMessage(Employee employee)
    {
        var missing = new List<string> { "รหัสพนักงาน" };
        if (string.IsNullOrWhiteSpace(employee.FirstName)) missing.Add("ชื่อ");
        if (string.IsNullOrWhiteSpace(employee.LastName)) missing.Add("นามสกุล");
        if (string.IsNullOrWhiteSpace(employee.Department)) missing.Add("แผนก");
        if (string.IsNullOrWhiteSpace(employee.Position)) missing.Add("ตำแหน่ง");
        return $"ข้อมูลไม่ครบ: {string.Join(", ", missing)}";
    }

    private static (string Title, string FirstName, string LastName) SplitThaiName(string fullName)
    {
        var value = fullName.Trim();
        var titles = new[] { "นางสาว", "นาย", "นาง", "ว่าที่ร้อยตรี", "ว่าที่ ร.ต.", "ดร." };
        var title = titles.FirstOrDefault(candidate => value.StartsWith(candidate, StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        if (title.Length > 0)
            value = value[title.Length..].Trim();
        var parts = value.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length switch
        {
            0 => (title, string.Empty, string.Empty),
            1 => (title, parts[0], string.Empty),
            _ => (title, parts[0], parts[1])
        };
    }

    private static DateOnly? Date(IExcelDataReader reader, IReadOnlyDictionary<string, int> headers, string name)
    {
        if (!headers.TryGetValue(NormalizeHeader(name), out var index))
            return null;
        var value = reader.GetValue(index);
        if (value is DateTime dateTime)
            return DateOnly.FromDateTime(dateTime);
        if (value is double serial)
            return DateOnly.FromDateTime(DateTime.FromOADate(serial));
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        if (DateOnly.TryParseExact(text, ["dd/MM/yyyy", "d/M/yyyy", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return parsed;
        return null;
    }

    private static string Cell(IExcelDataReader reader, IReadOnlyDictionary<string, int> headers, string name) =>
        headers.TryGetValue(NormalizeHeader(name), out var index) ? Value(reader, index) : string.Empty;

    private static string Value(IExcelDataReader reader, int index) =>
        Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;

    private static object? RawValue(IExcelDataReader reader, int index)
    {
        var value = reader.GetValue(index);
        return value is DateTime date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : value;
    }

    private static string NormalizeHeader(string value) =>
        string.Join(' ', value.Replace('\t', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim();

    private static void EnsureRequiredHeaders(IReadOnlyDictionary<string, int> headers, IEnumerable<string> required)
    {
        var missing = required.Where(name => !headers.ContainsKey(NormalizeHeader(name))).ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException($"ไม่พบคอลัมน์ที่จำเป็น: {string.Join(", ", missing)}");
    }

    private static string NormalizePhone(string value)
    {
        var digits = new string(value.Where(char.IsDigit).ToArray());
        return digits.Length == 9 ? $"0{digits}" : value.Trim();
    }

    private static string? NormalizeRecruitUrl(string value, int rowNumber)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var url = value.Trim();
        if (!RecruitDocumentUrl.IsValid(url))
        {
            throw new InvalidOperationException(
                $"URL เอกสาร Recruit แถว {rowNumber} ต้องเป็นลิงก์แบบเต็มที่ขึ้นต้นด้วย {RecruitDocumentUrl.SupportedFormats}");
        }
        return url;
    }

    private static void AddText(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Text).Value =
            string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    private static void AddDate(NpgsqlCommand command, string name, DateOnly? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Date).Value = value.HasValue ? value.Value : DBNull.Value;

    internal sealed record ImportRow(
        string SourceReferenceId,
        Employee Employee,
        string SourcePayload,
        string? RecruitUrl);
}
