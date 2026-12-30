using HrProject.AttendanceWorker;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;
using Npgsql;

if (args.Length == 1 && string.Equals(args[0], "--verify-attendance-decisions", StringComparison.OrdinalIgnoreCase))
{
    Verify("unreviewed late and absent", "ABSENT", 336, 144, false, false, "ABSENT", 336, 144);
    Verify("approved late, newly absent", "ABSENT", 336, 144, true, false, "ABSENT", 0, 144);
    Verify("approved absent, still late", "ABSENT", 336, 144, false, true, "LATE", 336, 0);
    Verify("both issues approved", "ABSENT", 336, 144, true, true, "PRESENT", 0, 0);
    Verify("approved late, leave covers absence", "PRESENT", 336, 0, true, false, "PRESENT", 0, 0);
    Verify("unfinished work day", "IN_PROGRESS", 0, 0, false, false, "IN_PROGRESS", 0, 0);
    Verify("one minute adjustment preserves the other calculation", "ABSENT", 30, 90, false, false, "ABSENT", 10, 90, adjustedLate: 10);
    Verify("zero is a saved adjustment", "ABSENT", 30, 90, false, false, "LATE", 30, 0, adjustedMissing: 0);
    Verify("explicit adjustment overrides an earlier waiver", "PRESENT", 0, 0, true, true, "ABSENT", 5, 15, adjustedLate: 5, adjustedMissing: 15);
    var normal = new FinalAttendanceResult("PRESENT", 0, 0);
    if (AttendanceDecisionPolicy.RequiresReview(normal, hasMiddayLeave: true, hasPendingResponse: false) ||
        !AttendanceDecisionPolicy.RequiresReview(normal, hasMiddayLeave: true, hasPendingResponse: true) ||
        !AttendanceDecisionPolicy.RequiresReview(new("LATE", 5, 0), hasMiddayLeave: true, hasPendingResponse: false) ||
        AttendanceDecisionPolicy.RequiresReview(new("ABSENT", 0, 60), hasMiddayLeave: false, hasPendingResponse: false))
        throw new InvalidOperationException("Attendance review flag cases failed.");
    Console.WriteLine("Attendance decision cases passed: 9; review flag cases passed: 4");
    return;
}

static void Verify(string name, string calculatedStatus, int late, int missing,
    bool approvedLate, bool approvedAbsent, string expectedStatus, int expectedLate, int expectedMissing,
    int? adjustedLate = null, int? adjustedMissing = null)
{
    var actual = AttendanceDecisionPolicy.Resolve(calculatedStatus, late, missing,
        approvedLate, approvedAbsent, adjustedLate, adjustedMissing);
    if (actual != new FinalAttendanceResult(expectedStatus, expectedLate, expectedMissing))
        throw new InvalidOperationException($"Attendance decision failed: {name}; actual={actual}");
}

var builder = Host.CreateApplicationBuilder(args);
var hrConnectionString = builder.Configuration.GetConnectionString("HrDatabase")
    ?? throw new InvalidOperationException("Connection string 'HrDatabase' is not configured.");
var settings = new NpgsqlConnectionStringBuilder(hrConnectionString);
if (settings.KeepAlive == 0) settings.KeepAlive = 30;

builder.Services.AddOptions<AttendanceWorkerOptions>()
    .Bind(builder.Configuration.GetSection("AttendanceWorker"))
    .PostConfigure(options =>
    {
        if (!string.Equals(options.RawScanRetentionDatabaseHost?.Trim(), settings.Host, StringComparison.OrdinalIgnoreCase))
            options.RawScanRetentionDays = null;
    })
    .Validate(options => options.RawScanRetentionDays is null or >= 2 and <= 3650,
        "AttendanceWorker:RawScanRetentionDays must be between 2 and 3650 days.")
    .ValidateOnStart();
builder.Services.Configure<WifiAttendanceOptions>(builder.Configuration.GetSection("WifiAttendance"));
builder.Services.Configure<DahuaAttendanceOptions>(builder.Configuration.GetSection("Dahua"));
builder.Services.AddSingleton(NpgsqlDataSource.Create(settings.ConnectionString));
builder.Services.AddSingleton<AttendanceProcessor>();
builder.Services.AddSingleton<WifiAttendanceImporter>();
builder.Services.AddSingleton<DahuaAttendanceImporter>();
builder.Services.AddSingleton<HistoricalAttendanceSources>();
builder.Services.AddHostedService<HikvisionAttendanceWorker>();

using var host = builder.Build();
DateOnly? RawScanCutoff() => host.Services.GetRequiredService<IOptions<AttendanceWorkerOptions>>()
    .Value.RawScanCutoff(DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)));

void EnsureDayCanBeImported(DateOnly date)
{
    if (RawScanCutoff() is { } cutoff && date < cutoff)
        throw new InvalidOperationException(
            $"Raw scans for {date:yyyy-MM-dd} are outside retention. Use the attendance recalculation queue instead.");
}

if (args.Length == 1 && string.Equals(args[0], "--import-dahua-daily", StringComparison.OrdinalIgnoreCase))
{
    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
    var lookbackDays = Math.Clamp(builder.Configuration.GetValue<int?>("Dahua:LookbackDays") ?? 3, 1, 7);
    var dates = Enumerable.Range(1, lookbackDays).Select(offset => today.AddDays(-offset));
    if (RawScanCutoff() is { } cutoff)
        dates = dates.Where(date => date >= cutoff);
    await host.Services.GetRequiredService<DahuaAttendanceImporter>()
        .ImportDatesAsync(dates, host.Services.GetRequiredService<AttendanceProcessor>(), CancellationToken.None);
    return;
}
if (args.Length >= 1 && string.Equals(args[0], "--import-dahua-date", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 3 || !DateOnly.TryParseExact(args[1], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var importDate) ||
        !string.Equals(args[2], "CONFIRM_DATE_ONLY", StringComparison.Ordinal))
        throw new ArgumentException("Usage: --import-dahua-date yyyy-MM-dd CONFIRM_DATE_ONLY");

    EnsureDayCanBeImported(importDate);
    await host.Services.GetRequiredService<DahuaAttendanceImporter>()
        .ImportDatesAsync([importDate], host.Services.GetRequiredService<AttendanceProcessor>(), CancellationToken.None);
    return;
}
if (args.Length >= 1 && string.Equals(args[0], "--audit-hikvision-date", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 2 || !DateOnly.TryParseExact(args[1], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var auditDate))
        throw new ArgumentException("Usage: --audit-hikvision-date yyyy-MM-dd");

    var sourceConnectionString = builder.Configuration.GetConnectionString("HikvisionDatabase")
        ?? throw new InvalidOperationException("Connection string 'HikvisionDatabase' is not configured.");
    await using var source = new SqlConnection(sourceConnectionString);
    await source.OpenAsync();
    const string sourceTableQuery = """
        SELECT TOP (1) s.name, t.name
        FROM sys.tables t
        JOIN sys.schemas s ON s.schema_id = t.schema_id
        JOIN sys.columns c ON c.object_id = t.object_id
        GROUP BY s.name, t.name
        HAVING COUNT(DISTINCT CASE WHEN LOWER(c.name) IN
            ('id','datetime','status','device','deviceno') THEN LOWER(c.name) END) = 5
        ORDER BY s.name, t.name
        """;
    string sourceSchema;
    string sourceTable;
    await using (var findTable = new SqlCommand(sourceTableQuery, source))
    await using (var reader = await findTable.ExecuteReaderAsync())
    {
        if (!await reader.ReadAsync()) throw new InvalidOperationException("Hikvision source table not found.");
        sourceSchema = reader.GetString(0);
        sourceTable = reader.GetString(1);
    }

    var qualifiedTable = $"[{sourceSchema.Replace("]", "]]", StringComparison.Ordinal)}].[{sourceTable.Replace("]", "]]", StringComparison.Ordinal)}]";
    var sql = $"""
        SELECT COUNT_BIG(*), MIN([datetime]), MAX([datetime]),
               SUM(CASE WHEN [datetime] >= @shiftEnd THEN CONVERT(bigint, 1) ELSE CONVERT(bigint, 0) END)
        FROM {qualifiedTable}
        WHERE [datetime] >= @start AND [datetime] < @end
        """;
    await using var command = new SqlCommand(sql, source) { CommandTimeout = 120 };
    command.Parameters.AddWithValue("start", auditDate.ToDateTime(TimeOnly.MinValue));
    command.Parameters.AddWithValue("end", auditDate.AddDays(1).ToDateTime(TimeOnly.MinValue));
    command.Parameters.AddWithValue("shiftEnd", auditDate.ToDateTime(new TimeOnly(18, 0)));
    await using var audit = await command.ExecuteReaderAsync();
    await audit.ReadAsync();
    Console.WriteLine($"Hikvision source {sourceSchema}.{sourceTable}, date={auditDate:yyyy-MM-dd}: " +
                      $"rows={audit.GetInt64(0)}, earliest={(audit.IsDBNull(1) ? "none" : audit.GetDateTime(1).ToString("s"))}, " +
                      $"latest={(audit.IsDBNull(2) ? "none" : audit.GetDateTime(2).ToString("s"))}, " +
                      $"scansFrom18={audit.GetInt64(3)}");
    return;
}
if (args.Length >= 1 && string.Equals(args[0], "--import-hikvision-date", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 3 || !DateOnly.TryParseExact(args[1], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var importDate) ||
        !string.Equals(args[2], "CONFIRM_DATE_ONLY", StringComparison.Ordinal))
        throw new ArgumentException("Usage: --import-hikvision-date yyyy-MM-dd CONFIRM_DATE_ONLY");

    EnsureDayCanBeImported(importDate);
    var importer = host.Services.GetServices<IHostedService>()
        .OfType<HikvisionAttendanceWorker>().Single();
    await importer.ImportDateOnlyAsync(importDate, CancellationToken.None);
    return;
}
if (args.Length >= 1 && string.Equals(args[0], "--rebuild-today-from-imported-scans", StringComparison.OrdinalIgnoreCase))
{
    var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
    await host.Services.GetRequiredService<AttendanceProcessor>()
        .RecalculateDateOnlyAsync(today, CancellationToken.None);
    return;
}
if (args.Length >= 1 && string.Equals(args[0], "--finalize-existing-attendance", StringComparison.OrdinalIgnoreCase))
{
    if (args.Length != 3 || !DateOnly.TryParseExact(args[1], "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var workDate) ||
        !string.Equals(args[2], "CONFIRM_EXISTING_ONLY", StringComparison.Ordinal))
        throw new ArgumentException(
            "Usage: --finalize-existing-attendance yyyy-MM-dd CONFIRM_EXISTING_ONLY");

    await host.Services.GetRequiredService<AttendanceProcessor>()
        .FinalizeExistingDateAsync(workDate, CancellationToken.None);
    return;
}

await host.RunAsync();
