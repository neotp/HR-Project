using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.AttendanceWorker;

internal sealed class DahuaSourceException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException)
{
}

public sealed class DahuaAttendanceImporter(
    IOptions<DahuaAttendanceOptions> options,
    NpgsqlDataSource dataSource,
    ILogger<DahuaAttendanceImporter> logger)
{
    private const string SearchPath = "/iams/api/v1.1/face/recognition/record/search-by-feature/page";
    private static readonly TimeSpan BangkokOffset = TimeSpan.FromHours(7);
    private readonly DahuaAttendanceOptions settings = options.Value;

    public async Task ImportDatesAsync(IEnumerable<DateOnly> dates, AttendanceProcessor processor,
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = CreateClient();
            var affected = new HashSet<AttendanceKey>();
            DahuaSourceException? sourceFailure = null;
            foreach (var date in dates.Distinct().OrderBy(date => date))
            {
                List<DahuaScan> scans;
                try
                {
                    scans = await FetchDateAsync(client, date, cancellationToken);
                }
                catch (DahuaSourceException exception)
                {
                    sourceFailure = exception;
                    logger.LogWarning(exception, "Skipping Dahua import for {WorkDate} and the remaining dates in this run", date);
                    break;
                }
                var inserted = await SaveDateAsync(date, scans, cancellationToken);
                var mapped = await LoadMappedKeysAsync(date, cancellationToken);
                affected.UnionWith(mapped);
                logger.LogInformation(
                    "Dahua {WorkDate}: fetched {Fetched}, inserted {Inserted}, mapped employee-days {Mapped}",
                    date, scans.Count, inserted, mapped.Count);
            }

            if (affected.Count > 0)
                await processor.RecalculateImportedCameraScansAsync(affected, cancellationToken);
            if (sourceFailure is not null)
            {
                await SaveSyncErrorAsync(sourceFailure.Message, cancellationToken);
                return;
            }
            await SaveSyncSuccessAsync(cancellationToken);
            logger.LogInformation("Dahua import completed; recalculated {Affected} employee-days", affected.Count);
        }
        catch (DahuaSourceException exception)
        {
            logger.LogWarning(exception, "Skipping Dahua import");
            await SaveSyncErrorAsync(exception.Message, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await SaveSyncErrorAsync(exception.Message, cancellationToken);
            throw;
        }
    }

    private Uri ValidateSettings()
    {
        if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new DahuaSourceException("Dahua:BaseUrl must be an absolute HTTPS URL.");
        if (string.IsNullOrWhiteSpace(settings.AccessKey) || string.IsNullOrWhiteSpace(settings.SecretKey))
            throw new DahuaSourceException("Dahua access key and secret key are not configured.");
        if (settings.PageSize is < 1 or > 50)
            throw new DahuaSourceException("Dahua:PageSize must be between 1 and 50.");
        if (!string.IsNullOrWhiteSpace(settings.ServerCertificateSha256) &&
            NormalizeFingerprint(settings.ServerCertificateSha256).Length != 64)
            throw new DahuaSourceException("Dahua:ServerCertificateSha256 must contain 64 hex digits.");
        return uri;
    }

    private HttpClient CreateClient()
    {
        var baseAddress = ValidateSettings();
        var pin = NormalizeFingerprint(settings.ServerCertificateSha256);
        var handler = new HttpClientHandler { AllowAutoRedirect = false };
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
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(45)
        };
    }

    private async Task<List<DahuaScan>> FetchDateAsync(
        HttpClient client, DateOnly date, CancellationToken cancellationToken,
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

        while (page <= 500)
        {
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
            var result = await SearchAsync(client, body, cancellationToken);
            if (OptionalString(result, "code") != "1000")
                throw new DahuaSourceException(
                    $"Dahua search failed for {date}: code={OptionalString(result, "code") ?? "unknown"}.");
            if (!result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("pageData", out var pageData) ||
                pageData.ValueKind != JsonValueKind.Array)
                throw new DahuaSourceException("Dahua search response has no pageData array.");

            var rows = pageData.EnumerateArray().ToArray();
            var newlySeen = 0;
            foreach (var row in rows)
            {
                var recordId = RequiredString(row, "id");
                if (!long.TryParse(RequiredString(row, "captureTime"), CultureInfo.InvariantCulture, out var capturedSeconds) ||
                    capturedSeconds < beginSeconds || capturedSeconds > endSeconds)
                    throw new DahuaSourceException($"Dahua search returned an invalid scan time for {date}.");
                if (!seen.Add(recordId)) continue;
                newlySeen++;
                scans.Add(new DahuaScan(recordId, OptionalString(row, "personId"),
                    DateTimeOffset.FromUnixTimeSeconds(capturedSeconds),
                    OptionalString(row, "channelId"), OptionalString(row, "channelName")));
            }
            if (rows.Length < settings.PageSize) return scans;
            if (newlySeen == 0)
                throw new DahuaSourceException("Dahua pagination returned a repeated page.");
            var last = rows[^1];
            var nextTime = RequiredString(last, "captureTime");
            var nextId = RequiredString(last, "id");
            if (nextTime == splitTime && nextId == splitId)
                throw new DahuaSourceException("Dahua pagination cursor did not advance.");
            splitTime = nextTime;
            splitId = nextId;
            page++;
        }
        throw new DahuaSourceException($"Dahua pagination exceeded 500 pages for {date}.");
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

        using var client = CreateClient();
        var scans = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var personId in personIds)
        {
            foreach (var scan in await FetchDateAsync(client, key.WorkDate, token, personId))
            {
                if (!string.Equals(scan.PersonId, personId, StringComparison.Ordinal))
                    throw new DahuaSourceException("Dahua returned a record outside the requested person.");
                scans.TryAdd(scan.RecordId, scan.CapturedAt.ToOffset(BangkokOffset).DateTime);
            }
        }
        return scans.Values.ToArray();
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

    private async Task<JsonElement> SearchAsync(HttpClient client, object body, CancellationToken cancellationToken)
    {
        const string contentType = "application/json;charset=UTF-8";
        const string language = "en";
        const string algorithm = "HMAC-SHA256";
        const string signedHeaders = "accept-language;content-type;host;timestamp";
        var uri = new Uri(client.BaseAddress!, SearchPath);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var canonicalRequest = $"POST\n{uri.AbsolutePath}\naccept-language:{language}\ncontent-type:{contentType}\nhost:{uri.Host}:{uri.Port}\ntimestamp:{timestamp}\n{signedHeaders}";
        var requestHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant();
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.SecretKey),
            Encoding.UTF8.GetBytes($"{algorithm}\n{requestHash}"));
        var authorization = $"{algorithm} Credential={settings.AccessKey},SignedHeaders={signedHeaders},Signature={Convert.ToHexString(signature).ToLowerInvariant()}";

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        request.Headers.TryAddWithoutValidation("Accept-Language", language);
        request.Headers.TryAddWithoutValidation("Timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("Cms-Authorization", authorization);
        request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body));
        request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);

        try
        {
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new DahuaSourceException($"Dahua search returned HTTP {(int)response.StatusCode}.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            return document.RootElement.Clone();
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new DahuaSourceException("Dahua search timed out.", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException)
        {
            throw new DahuaSourceException("Dahua search connection or response failed.", exception);
        }
    }

    private static string RequiredString(JsonElement element, string name) =>
        OptionalString(element, name) ??
        throw new DahuaSourceException($"Dahua response is missing {name}.");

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
