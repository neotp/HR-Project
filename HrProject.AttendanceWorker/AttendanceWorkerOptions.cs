namespace HrProject.AttendanceWorker;

public sealed class AttendanceWorkerOptions
{
    public bool Enabled { get; set; } = true;
    public int PollIntervalSeconds { get; set; } = 60;
    public int InitialLookbackDays { get; set; } = 45;
    public int BatchSize { get; set; } = 5000;
    public int ReconciliationLookbackDays { get; set; } = 3;
    public int ReconciliationIntervalMinutes { get; set; } = 60;
    public string? SourceSchema { get; set; }
    public string? SourceTable { get; set; }
    public string TimeZone { get; set; } = "SE Asia Standard Time";
    public string? MinimumWorkDate { get; set; }
    public int? RawScanRetentionDays { get; set; }
    public string? RawScanRetentionDatabaseHost { get; set; }

    internal DateOnly? RawScanCutoff(DateOnly today) => RawScanRetentionDays is { } days
        ? today.AddDays(1 - days)
        : null;
}
