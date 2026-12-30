namespace HrProject.Shared.Models;

public record AttendanceCalendarEventDto(
    long Id,
    string EmployeeId,
    DateOnly EventDate,
    string EventType,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string? Title,
    string? Details,
    string Status,
    string? CreatedBy,
    string? CreatedByName,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? ReviewedBy,
    string? ReviewedByName,
    DateTimeOffset? ReviewedAt,
    string? ReviewNote);

public sealed record SaveAttendanceCalendarEventRequest(
    DateOnly EventDate,
    string EventType,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string? Title,
    string? Details);

public sealed record CreateAttendanceCalendarEventsRequest(
    DateOnly[] Dates,
    string EventType,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string? Title,
    string? Details)
{
    public const int MaximumDates = 366;
}

public sealed record CreateAttendanceCalendarEventsResult(int CreatedCount, int SkippedCount);

public static class AttendanceEventTitleRules
{
    public static bool IsMeeting(string? eventType) =>
        string.Equals(eventType?.Trim(), "CUSTOMER_VISIT", StringComparison.OrdinalIgnoreCase);

    public static string RequiredMessage(string? eventType) =>
        IsMeeting(eventType) ? "กรุณาระบุหัวข้อการประชุม" : "กรุณาระบุหัวข้อ Event";
}

public sealed record AttendanceCalendarEventReviewDto(
    long Id,
    string EmployeeId,
    string EmployeeName,
    string Department,
    DateOnly EventDate,
    string EventType,
    string EventTypeName,
    TimeOnly StartTime,
    TimeOnly EndTime,
    string? Title,
    string? Details,
    string Status,
    string? CreatedBy,
    string? CreatedByName,
    DateTimeOffset CreatedAt,
    string? ReviewedBy,
    string? ReviewedByName,
    DateTimeOffset? ReviewedAt,
    string? ReviewNote)
{
    public string EmployeeEnglishName { get; init; } = string.Empty;
}

public sealed record ReviewAttendanceCalendarEventRequest(
    string Decision,
    string? ReviewNote);
