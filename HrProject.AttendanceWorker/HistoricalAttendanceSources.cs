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

    internal async Task<HistoricalAttendanceDay> ReadAsync(AttendanceKey key, CancellationToken token)
    {
        var hikvisionTask = ReadHikvisionAsync(key, token);
        var dahuaTask = dahua.ReadEmployeeScansAsync(key, token);
        var wifiTask = wifi.ReadEmployeeFirstConnectionAsync(key, token);
        await Task.WhenAll(hikvisionTask, dahuaTask, wifiTask);

        var scans = (await hikvisionTask).Select(time => new HistoricalCameraScan(time, "HIKVISION"))
            .Concat((await dahuaTask).Select(time => new HistoricalCameraScan(time, "DAHUA")))
            .ToArray();
        return new HistoricalAttendanceDay(scans, await wifiTask);
    }

    private async Task<DateTime[]> ReadHikvisionAsync(AttendanceKey key, CancellationToken token)
    {
        var connectionString = configuration.GetConnectionString("HikvisionDatabase")
            ?? throw new InvalidOperationException("Hikvision attendance source is not configured.");
        await using var source = new SqlConnection(connectionString);
        await source.OpenAsync(token);
        var table = await HikvisionAttendanceWorker.ResolveSourceTable(source, options.Value, token);
        var qualified = $"{HikvisionAttendanceWorker.Quote(table.Schema)}.{HikvisionAttendanceWorker.Quote(table.Table)}";
        var sql = $"""
            SELECT CONVERT(datetime2, [datetime]), CONVERT(nvarchar(300), [DeviceNo])
            FROM {qualified}
            WHERE [datetime] >= @start AND [datetime] < @end
              AND LTRIM(RTRIM(CONVERT(nvarchar(50), [ID]))) COLLATE Latin1_General_100_BIN2 = @employee_id
            """;
        await using var command = new SqlCommand(sql, source) { CommandTimeout = 45 };
        command.Parameters.Add("start", SqlDbType.DateTime2).Value = key.WorkDate.ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("end", SqlDbType.DateTime2).Value = key.WorkDate.AddDays(1).ToDateTime(TimeOnly.MinValue);
        command.Parameters.Add("employee_id", SqlDbType.NVarChar, 50).Value = key.EmployeeId;
        var scans = new HashSet<(DateTime Time, string? Device)>();
        await using var reader = await command.ExecuteReaderAsync(token);
        while (await reader.ReadAsync(token))
            scans.Add((reader.GetDateTime(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        return scans.Select(scan => scan.Time).ToArray();
    }

    internal async Task PruneAsync(DateOnly cutoff, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("HikvisionDatabase")))
            throw new InvalidOperationException("Hikvision attendance source is not configured.");
        dahua.ValidateSettings();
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
