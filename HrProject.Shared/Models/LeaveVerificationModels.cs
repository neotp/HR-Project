namespace HrProject.Shared.Models;

public sealed record LeaveVerificationEntryDto(
    long DocumentId,
    string DocumentNo,
    string EmployeeId,
    string EmployeeName,
    string Department,
    string LeaveTypeName,
    DateOnly LeaveDate,
    TimeOnly StartTime,
    decimal LeaveHours,
    string LeaveReason,
    string DocumentStatus,
    bool? HasMedicalCertificate,
    LeaveVerificationReceiptDto? Verification,
    int CommentCount = 0);

public sealed record LeaveVerificationReceiptDto(
    string EmployeeId,
    string EmployeeName,
    DateTimeOffset VerifiedAt);

public sealed record LeaveVerificationPageDto(
    IReadOnlyList<LeaveVerificationEntryDto> Items,
    int TotalItems);

public sealed record LeaveVerificationSelectionDto(long DocumentId, string DocumentNo);
