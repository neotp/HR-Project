using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.AttendanceWorker;

public sealed class HistoricalAttendanceSources(
    IConfiguration configuration,
    IOptions<AttendanceWorkerOptions> options,
    IOptions<WifiAttendanceOptions> wifiOptions,
    NpgsqlDataSource dataSource,
    DahuaAttendanceImporter dahua,
    WifiAttendanceImporter wifi,
    ILogger<HistoricalAttendanceSources> logger)
{
    private static readonly TimeSpan BangkokOffset = TimeSpan.FromHours(7);
    private static readonly TimeSpan DahuaRetryDelay = TimeSpan.FromMinutes(15);
    private DateTimeOffset retryDahuaAt;

    internal async Task<HistoricalAttendanceDay> ReadAsync(AttendanceKey key, CancellationToken token)
    {
        var hikvisionTask = ReadHikvisionAsync(key, token);
        var dahuaTask = ReadDahuaAsync(key, token);
        var wifiTask = wifi.ReadEmployeeFirstConnectionAsync(key, token);
        await Task.WhenAll(hikvisionTask, dahuaTask, wifiTask);

        var scans = (await hikvisionTask).Select(time => new HistoricalCameraScan(time, "HIKVISION"))
            .Concat((await dahuaTask).Select(time => new HistoricalCameraScan(time, "DAHUA")))
            .ToArray();
        return new HistoricalAttendanceDay(scans, await wifiTask);
    }

    private async Task<DateTime[]> ReadDahuaAsync(AttendanceKey key, CancellationToken token)
    {
        if (DateTimeOffset.UtcNow >= retryDahuaAt)
        {
            try
            {
                return await dahua.ReadEmployeeScansAsync(key, token);
            }
            catch (DahuaSourceException exception)
            {
                retryDahuaAt = DateTimeOffset.UtcNow.Add(DahuaRetryDelay);
                logger.LogWarning(exception,
                    "Historical attendance is using stored Dahua scans and other attendance sources. Live Dahua will be retried after {RetryAt}.",
                    retryDahuaAt);
            }
        }

        const string sql = """
            SELECT scan.captured_local_at
            FROM public.attendance_dahua_scans scan
            JOIN public.attendance_dahua_person_mappings mapping ON mapping.person_id = scan.person_id
            WHERE mapping.employee_code = @employee_id
              AND scan.captured_local_at >= @start AND scan.captured_local_at < @end
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", key.EmployeeId);
        var start = key.WorkDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.AddWithValue("start", start);
        command.Parameters.AddWithValue("end", start.AddDays(1));
        var scans = new List<DateTime>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            scans.Add(reader.GetDateTime(0));
        return scans.ToArray();
    }

    private async Task<DateTime[]> ReadHikvisionAsync(AttendanceKey key, CancellationToken token)
    {
        var sourceIds = await GetHikvisionSourceIdsAsync(key.EmployeeId, token);
        var connectionString = configuration.GetConnectionString("HikvisionDatabase")
            ?? throw new InvalidOperationException("Hikvision attendance source is not configured.");
        await using var source = new SqlConnection(connectionString);
        await source.OpenAsync(token);
        var table = await HikvisionAttendanceWorker.ResolveSourceTable(source, options.Value, token);
        var qualified = $"{HikvisionAttendanceWorker.Quote(table.Schema)}.{HikvisionAttendanceWorker.Quote(table.Table)}";
        var idParameters = string.Join(", ", sourceIds.Select((_, index) => $"@employee_id_{index}"));
        var sql = $"""
            SELECT CONVERT(datetime2, [datetime]), CONVERT(nvarchar(300), [DeviceNo])
            FROM {qualified}
            WHERE [datetime] >= @start AND [datetime] < @end
              AND LTRIM(RTRIM(CONVERT(nvarchar(50), [ID]))) COLLATE Latin1_General_100_BIN2 IN ({idParameters})
            """;
        await using var command = new SqlCommand(sql, source) { CommandTimeout = 45 };
        command.Parameters.Add("start", SqlDbType.DateTime2).Value = key.WorkDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("end", SqlDbType.DateTime2).Value = key.WorkDate.AddDays(1).ToDateTime(TimeOnly.MinValue);
        for (var index = 0; index < sourceIds.Count; index++)
            command.Parameters.Add($"employee_id_{index}", SqlDbType.NVarChar, 50).Value = sourceIds[index];
        var scans = new HashSet<(DateTime Time, string? Device)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            scans.Add((reader.GetDateTime(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return scans.Select(scan => scan.Time).ToArray();
    }

    private async Task<List<string>> GetHikvisionSourceIdsAsync(string employeeId, CancellationToken token)
    {
        var sourceIds = new List<string> { employeeId };
        if (employeeId.Length != 6 || employeeId[0] != '0' || !employeeId.All(char.IsAsciiDigit))
            return sourceIds;

        // Use the same exact-code precedence as the live attendance_camera_scans view.
        const string sql = """
            SELECT candidate.source_id
            FROM generate_series(1, 5) AS lengths(width)
            CROSS JOIN LATERAL (SELECT right(@employee_id, lengths.width) AS source_id) candidate
            WHERE lpad(candidate.source_id, 6, '0') = @employee_id
              AND NOT EXISTS (SELECT FROM public.employees e WHERE e.employee_code=candidate.source_id)
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", employeeId);
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            sourceIds.Add(reader.GetString(0));
        return sourceIds;
    }

    internal async Task PruneAsync(DateOnly cutoff, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("HikvisionDatabase")))
            throw new InvalidOperationException("Hikvision attendance source is not configured.");
        wifi.ValidateHistoricalSettings();

        var localCutoff = cutoff.ToDateTime(TimeOnly.MinValue);
        var utcCutoff = new DateTimeOffset(localCutoff, BangkokOffset).UtcDateTime;
        const string sql = """
            WITH hikvision AS (
                DELETE FROM public.attendance_raw_scans
                WHERE source_system = 'HIKVISION' AND captured_at < @local_cutoff RETURNING 1
            ), dahua AS (
                DELETE FROM public.attendance_dahua_scans WHERE captured_at < @utc_cutoff RETURNING 1
            ), wifi AS (
                DELETE FROM public.attendance_wifi_connections
                WHERE @wifi_enabled AND start_at < @utc_cutoff RETURNING 1
            )
            SELECT (SELECT count(*) FROM hikvision), (SELECT count(*) FROM dahua), (SELECT count(*) FROM wifi)
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("local_cutoff", NpgsqlDbType.Timestamp, localCutoff);
        command.Parameters.AddWithValue("utc_cutoff", NpgsqlDbType.TimestampTz, utcCutoff);
        command.Parameters.AddWithValue("wifi_enabled", wifiOptions.Value.Enabled);
        await using var results = await command.ExecuteReaderAsync(token);
        if (await results.ReadAsync(token))
            logger.LogInformation("Pruned attendance before {Cutoff}: Hikvision {Hikvision}, Dahua {Dahua}, Wi-Fi {Wifi}",
                cutoff, results.GetInt64(0), results.GetInt64(1), results.GetInt64(2));
    }
}

internal sealed record HistoricalAttendanceDay(HistoricalCameraScan[] Scans, DateTime? FirstWifi);
internal sealed record HistoricalCameraScan(DateTime Time, string Source);
