namespace HrProject.Client.Services;

internal static class AttendanceEventTitleDefaults
{
    public static string? ForType(string? eventType) => eventType?.Trim().ToUpperInvariant() switch
    {
        "WORK_FROM_HOME" or "WORK_FROM_HOME_NOT_FULL" => "WFH",
        _ => null
    };
}
