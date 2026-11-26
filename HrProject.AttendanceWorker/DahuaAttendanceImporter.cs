using System.Globalization;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.AttendanceWorker;

public sealed class DahuaAttendanceImporter(
    IOptions<DahuaAttendanceOptions> options,
    NpgsqlDataSource dataSource,
    ILogger<DahuaAttendanceImporter> logger)
{
    private const string AuthorizePath = "/brms/api/v1.0/accounts/authorize";
    private const string SearchPath = "/iams/api/v1.1/face/recognition/record/search-by-feature/page";
    private const string KeepalivePath = "/brms/api/v1.0/accounts/keepalive";
    private const string LogoutPath = "/brms/api/v1.0/accounts/unauthorize";
    private static readonly TimeSpan BangkokOffset = TimeSpan.FromHours(7);
    private readonly DahuaAttendanceOptions settings = options.Value;

    public async Task ImportDatesAsync(IEnumerable<DateOnly> dates, AttendanceProcessor processor,
        CancellationToken cancellationToken)
    {
        ValidateSettings();
        using var client = CreateClient();
        string? sessionToken = null;
        try
        {
            sessionToken = await LoginAsync(client, cancellationToken);
            client.DefaultRequestHeaders.Add("X-Subject-Token", sessionToken);
            client.DefaultRequestHeaders.Add("Accept-Language", "en");

            var affected = new HashSet<AttendanceKey>();
            foreach (var date in dates.Distinct().OrderBy(date => date))
            {
                var scans = await FetchDateAsync(client, date, sessionToken, cancellationToken);
                var inserted = await SaveDateAsync(date, scans, cancellationToken);
                var mapped = await LoadMappedKeysAsync(date, cancellationToken);
                affected.UnionWith(mapped);
                logger.LogInformation(
                    "Dahua {WorkDate}: fetched {Fetched}, inserted {Inserted}, mapped employee-days {Mapped}",
                    date, scans.Count, inserted, mapped.Count);
            }

            await processor.RecalculateImportedCameraScansAsync(affected, cancellationToken);
            await SaveSyncSuccessAsync(cancellationToken);
            logger.LogInformation("Dahua import completed; recalculated {Affected} employee-days", affected.Count);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await SaveSyncErrorAsync(exception.Message, cancellationToken);
            throw;
        }
        finally
        {
            if (sessionToken is not null)
                await LogoutAsync(client);
        }
    }

    internal void ValidateSettings()
    {
        if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Dahua:BaseUrl must be an absolute HTTPS URL.");
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(settings.Password))
            throw new InvalidOperationException("Dahua username and password are not configured.");
        if (settings.PageSize is < 1 or > 50)
            throw new InvalidOperationException("Dahua:PageSize must be between 1 and 50.");
        if (!string.IsNullOrWhiteSpace(settings.ServerCertificateSha256) &&
            NormalizeFingerprint(settings.ServerCertificateSha256).Length != 64)
            throw new InvalidOperationException("Dahua:ServerCertificateSha256 must contain 64 hex digits.");
    }

    private HttpClient CreateClient()
    {
        var pin = NormalizeFingerprint(settings.ServerCertificateSha256);
        var handler = new HttpClientHandler();
        if (pin.Length > 0)
        {
            handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                certificate is not null &&
                string.Equals(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())),
                    pin, StringComparison.OrdinalIgnoreCase);
        }
        // Without a pin, HttpClient uses normal certificate-chain validation.
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    private async Task<string> LoginAsync(HttpClient client, CancellationToken cancellationToken)
    {
        var first = await PostJsonAsync(client, AuthorizePath, new
        {
            userName = settings.Username,
            ipAddress = "",
            clientType = "API_CLIENT"
        }, cancellationToken);
        var realm = RequiredString(first, "realm");
        var randomKey = RequiredString(first, "randomKey");
        var encryptType = OptionalString(first, "encryptType")
            ?? (first.TryGetProperty("supportEncryptTypes", out var supported) &&
                supported.ValueKind == JsonValueKind.Array && supported.GetArrayLength() > 0
                ? supported[0].GetString() : null)
            ?? "SHA256";
        if (encryptType is not ("MD5" or "SHA256"))
            throw new InvalidOperationException($"Unsupported Dahua encryptType: {encryptType}");

        var publicKey = OptionalString(first, "adaptivePublicKey")
            ?? RequiredString(first, "publickey");
        using var rsa = RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        static string Digest(string value, string algorithm) => algorithm == "MD5"
            ? Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant()
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

        string signature;
        if (encryptType == "MD5")
        {
            var ha1 = Digest(settings.Password, "MD5");
            ha1 = Digest(settings.Username + ha1, "MD5");
            ha1 = Digest(ha1, "MD5");
            ha1 = Digest($"{settings.Username}:{realm}:{ha1}", "MD5");
            signature = Digest($"{ha1}:{randomKey}", "MD5");
        }
        else
        {
            var ha1 = Digest($"{settings.Username}:{realm}:{settings.Password}", "SHA256");
            var ha2 = Digest($"POST:{AuthorizePath}", "SHA256");
            signature = Digest($"{ha1}:{randomKey}:{ha2}", "SHA256");
        }

        string Encrypt(string value) => Convert.ToBase64String(
            rsa.Encrypt(Encoding.UTF8.GetBytes(value), RSAEncryptionPadding.Pkcs1));
        var aesKey = Guid.NewGuid().ToString("N");
        var aesVector = Guid.NewGuid().ToString("N")[16..];
        var second = await PostJsonAsync(client, AuthorizePath, new
        {
            mac = "",
            deviceSN = "",
            encryptType,
            signature,
            userName = settings.Username,
            randomKey,
            publicKey = "",
            ipAddress = "",
            clientType = "API_CLIENT",
            userType = "0",
            secretKey = Encrypt(aesKey),
            secretVector = Encrypt(aesVector),
            loginType = "1",
            graphicVerifyCode = ""
        }, cancellationToken);
        var token = OptionalString(second, "token");
        if (string.IsNullOrWhiteSpace(token))
            throw new InvalidOperationException(
                $"Dahua login failed: code={OptionalString(second, "code") ?? "unknown"}, " +
                $"desc={OptionalString(second, "desc") ?? "unknown"}.");
        return token;
    }

    private async Task<List<DahuaScan>> FetchDateAsync(
        HttpClient client, DateOnly date, string sessionToken, CancellationToken cancellationToken,
        string personId = "")
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), BangkokOffset);
        var end = start.AddDays(1);
        var beginSeconds = start.ToUnixTimeSeconds();
        var endSeconds = end.ToUnixTimeSeconds() - 1;
        var scans = new List<DahuaScan>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var page = 1;
        var splitTime = "";
        var splitId = "";
        var lastKeepalive = DateTimeOffset.UtcNow;

        while (page <= 500)
        {
            if (DateTimeOffset.UtcNow - lastKeepalive >= TimeSpan.FromSeconds(20))
            {
                var alive = await PutJsonAsync(client, KeepalivePath,
                    new { token = sessionToken }, cancellationToken);
                if (OptionalString(alive, "code") is { } code && code != "1000")
                    throw new InvalidOperationException($"Dahua keepalive failed: code={code}.");
                lastKeepalive = DateTimeOffset.UtcNow;
            }

            var body = new
            {
                channelIds = Array.Empty<string>(),
                beginTime = beginSeconds.ToString(CultureInfo.InvariantCulture),
                endTime = endSeconds.ToString(CultureInfo.InvariantCulture),
                personId,
                page = page.ToString(CultureInfo.InvariantCulture),
                pageSize = settings.PageSize.ToString(CultureInfo.InvariantCulture),
                currentPage = "1",
                orderType = "1",
                orderDirection = "1",
                splitTime,
                splitId
            };
            var result = await PostJsonAsync(client, SearchPath, body, cancellationToken);
            if (OptionalString(result, "code") != "1000")
                throw new InvalidOperationException(
                    $"Dahua search failed for {date}: code={OptionalString(result, "code") ?? "unknown"}, " +
                    $"desc={OptionalString(result, "desc") ?? "unknown"}.");
            if (!result.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("pageData", out var pageData) ||
                pageData.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("Dahua search response has no pageData array.");

            var rows = pageData.EnumerateArray().ToArray();
            if (rows.Length > settings.PageSize)
                throw new InvalidOperationException("Dahua search returned more rows than the requested page size.");
            var newlySeen = 0;
            foreach (var row in rows)
            {
                var recordId = RequiredString(row, "id");
                var capturedSeconds = long.Parse(RequiredString(row, "captureTime"),
                    CultureInfo.InvariantCulture);
                if (capturedSeconds < beginSeconds || capturedSeconds > endSeconds)
                    throw new InvalidOperationException($"Dahua search returned an event outside {date}.");
                if (!seen.Add(recordId)) continue;
                newlySeen++;
                scans.Add(new DahuaScan(recordId, OptionalString(row, "personId"),
                    DateTimeOffset.FromUnixTimeSeconds(capturedSeconds),
                    OptionalString(row, "channelId"), OptionalString(row, "channelName")));
            }
            if (rows.Length < settings.PageSize) return scans;
            if (newlySeen == 0)
                throw new InvalidOperationException("Dahua pagination returned a repeated page.");
            var last = rows[^1];
            var nextTime = RequiredString(last, "captureTime");
            var nextId = RequiredString(last, "id");
            if (nextTime == splitTime && nextId == splitId)
                throw new InvalidOperationException("Dahua pagination cursor did not advance.");
            splitTime = nextTime;
            splitId = nextId;
            page++;
        }
        throw new InvalidOperationException($"Dahua pagination exceeded 500 pages for {date}.");
    }

    internal async Task<DateTime[]> ReadEmployeeScansAsync(AttendanceKey key, CancellationToken token)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT person_id FROM public.attendance_dahua_person_mappings
            WHERE employee_code = @employee_id ORDER BY person_id
            """);
        command.Parameters.AddWithValue("employee_id", key.EmployeeId);
        var personIds = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(token))
            while (await reader.ReadAsync(token)) personIds.Add(reader.GetString(0));
        if (personIds.Count == 0) return [];

        ValidateSettings();
        using var client = CreateClient();
        var session = await LoginAsync(client, token);
        client.DefaultRequestHeaders.Add("X-Subject-Token", session);
        client.DefaultRequestHeaders.Add("Accept-Language", "en");
        try
        {
            var scans = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            foreach (var personId in personIds)
            {
                foreach (var scan in await FetchDateAsync(client, key.WorkDate, session, token, personId))
                {
                    if (!string.Equals(scan.PersonId, personId, StringComparison.Ordinal))
                        throw new InvalidOperationException("Dahua returned a record outside the requested person.");
                    scans.TryAdd(scan.RecordId, scan.CapturedAt.ToOffset(BangkokOffset).DateTime);
                }
            }
            return scans.Values.ToArray();
        }
        finally
        {
            await LogoutAsync(client);
        }
    }

    private async Task<int> SaveDateAsync(
        DateOnly date, IReadOnlyCollection<DahuaScan> scans, CancellationToken cancellationToken)
    {
        var (startUtc, endUtc) = UtcRange(date);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var stage = new NpgsqlCommand("""
            CREATE TEMP TABLE dahua_import_stage
            (source_record_id text, person_id varchar(100), captured_at timestamptz,
             captured_local_at timestamp,
             channel_id varchar(200), channel_name varchar(200)) ON COMMIT DROP
            """, connection, transaction))
            await stage.ExecuteNonQueryAsync(cancellationToken);

        await using (var importer = await connection.BeginBinaryImportAsync("""
            COPY dahua_import_stage
                (source_record_id, person_id, captured_at, captured_local_at,
                 channel_id, channel_name)
            FROM STDIN (FORMAT BINARY)
            """, cancellationToken))
        {
            foreach (var scan in scans)
            {
                await importer.StartRowAsync(cancellationToken);
                await importer.WriteAsync(scan.RecordId, NpgsqlDbType.Text, cancellationToken);
                if (scan.PersonId is null) await importer.WriteNullAsync(cancellationToken);
                else await importer.WriteAsync(scan.PersonId, NpgsqlDbType.Varchar, cancellationToken);
                await importer.WriteAsync(scan.CapturedAt.UtcDateTime,
                    NpgsqlDbType.TimestampTz, cancellationToken);
                await importer.WriteAsync(scan.CapturedAt.ToOffset(BangkokOffset).DateTime,
                    NpgsqlDbType.Timestamp, cancellationToken);
                if (scan.ChannelId is null) await importer.WriteNullAsync(cancellationToken);
                else await importer.WriteAsync(scan.ChannelId, NpgsqlDbType.Varchar, cancellationToken);
                if (scan.ChannelName is null) await importer.WriteNullAsync(cancellationToken);
                else await importer.WriteAsync(scan.ChannelName, NpgsqlDbType.Varchar, cancellationToken);
            }
            await importer.CompleteAsync(cancellationToken);
        }

        await using var merge = new NpgsqlCommand("""
            INSERT INTO public.attendance_dahua_scans
                (source_record_id, person_id, captured_at, captured_local_at,
                 channel_id, channel_name)
            SELECT source_record_id, person_id, captured_at, captured_local_at,
                   channel_id, channel_name
            FROM dahua_import_stage
            ON CONFLICT (source_record_id) DO NOTHING
            """, connection, transaction);
        var inserted = await merge.ExecuteNonQueryAsync(cancellationToken);

        // Match numeric IDs only when exactly one HR code normalizes to that ID.
        // Existing manual mappings are never overwritten by an automatic match.
        await using var map = new NpgsqlCommand("""
            WITH source_people AS (
                SELECT DISTINCT person_id
                FROM public.attendance_dahua_scans
                WHERE captured_at >= @start_utc AND captured_at < @end_utc
                  AND person_id IS NOT NULL AND person_id <> ''
            ), candidates AS (
                SELECT source.person_id, employee.employee_code
                FROM source_people source
                JOIN public.employees employee ON
                    CASE WHEN source.person_id ~ '^[0-9]+$'
                         THEN COALESCE(NULLIF(ltrim(source.person_id, '0'), ''), '0')
                         ELSE lower(trim(source.person_id)) END =
                    CASE WHEN employee.employee_code ~ '^[0-9]+$'
                         THEN COALESCE(NULLIF(ltrim(employee.employee_code, '0'), ''), '0')
                         ELSE lower(trim(employee.employee_code)) END
            ), unambiguous AS (
                SELECT person_id, min(employee_code) AS employee_code
                FROM candidates GROUP BY person_id HAVING count(*) = 1
            )
            INSERT INTO public.attendance_dahua_person_mappings
                (person_id, employee_code, mapping_source)
            SELECT person_id, employee_code, 'AUTO' FROM unambiguous
            ON CONFLICT (person_id) DO NOTHING
            """, connection, transaction);
        map.Parameters.AddWithValue("start_utc", NpgsqlDbType.TimestampTz, startUtc);
        map.Parameters.AddWithValue("end_utc", NpgsqlDbType.TimestampTz, endUtc);
        await map.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return inserted;
    }

    private async Task<HashSet<AttendanceKey>> LoadMappedKeysAsync(
        DateOnly date, CancellationToken cancellationToken)
    {
        var (startUtc, endUtc) = UtcRange(date);
        await using var command = dataSource.CreateCommand("""
            SELECT DISTINCT mapping.employee_code
            FROM public.attendance_dahua_scans scan
            JOIN public.attendance_dahua_person_mappings mapping
              ON mapping.person_id = scan.person_id
            WHERE scan.captured_at >= @start_utc AND scan.captured_at < @end_utc
            """);
        command.Parameters.AddWithValue("start_utc", NpgsqlDbType.TimestampTz, startUtc);
        command.Parameters.AddWithValue("end_utc", NpgsqlDbType.TimestampTz, endUtc);
        var affected = new HashSet<AttendanceKey>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            affected.Add(new AttendanceKey(reader.GetString(0), date));
        return affected;
    }

    private static (DateTime Start, DateTime End) UtcRange(DateOnly date)
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), BangkokOffset);
        return (start.UtcDateTime, start.AddDays(1).UtcDateTime);
    }

    private async Task SaveSyncSuccessAsync(CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            INSERT INTO public.attendance_sync_states(source_system, last_success_at, last_error)
            VALUES ('DAHUA', CURRENT_TIMESTAMP, NULL)
            ON CONFLICT (source_system) DO UPDATE SET
                last_success_at = CURRENT_TIMESTAMP, last_error = NULL,
                updated_at = CURRENT_TIMESTAMP
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task SaveSyncErrorAsync(string error, CancellationToken cancellationToken)
    {
        try
        {
            await using var command = dataSource.CreateCommand("""
                INSERT INTO public.attendance_sync_states(source_system, last_error)
                VALUES ('DAHUA', @error)
                ON CONFLICT (source_system) DO UPDATE SET
                    last_error = EXCLUDED.last_error, updated_at = CURRENT_TIMESTAMP
                """);
            command.Parameters.AddWithValue("error", error.Length > 2000 ? error[..2000] : error);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not save Dahua sync error");
        }
    }

    private async Task LogoutAsync(HttpClient client)
    {
        try
        {
            var result = await PostJsonAsync(client, LogoutPath, new { }, CancellationToken.None);
            if (OptionalString(result, "code") != "1000")
                logger.LogWarning("Dahua logout returned code {Code}", OptionalString(result, "code"));
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Dahua logout failed; the token will expire on the server");
        }
    }

    private static async Task<JsonElement> PostJsonAsync(
        HttpClient client, string path, object body, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync(path, body, cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.Clone();
    }

    private static async Task<JsonElement> PutJsonAsync(
        HttpClient client, string path, object body, CancellationToken cancellationToken)
    {
        using var response = await client.PutAsJsonAsync(path, body, cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.Clone();
    }

    private static string RequiredString(JsonElement element, string name) =>
        OptionalString(element, name) ??
        throw new InvalidOperationException($"Dahua response is missing {name}.");

    private static string? OptionalString(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static string NormalizeFingerprint(string value) =>
        new(value.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    private sealed record DahuaScan(
        string RecordId, string? PersonId, DateTimeOffset CapturedAt,
        string? ChannelId, string? ChannelName);
}
