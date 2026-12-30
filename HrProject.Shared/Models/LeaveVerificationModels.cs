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
    int CommentCount = 0)
{
    public string LeaveTypeCode { get; init; } = string.Empty;
    public string? ApproverName { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? LeaveKind { get; init; }
    public long LeaveTypeId { get; init; }
}

public sealed record LeaveVerificationReceiptDto(
    string EmployeeId,
    string EmployeeName,
    DateTimeOffset VerifiedAt);

public sealed record LeaveVerificationPageDto(
    IReadOnlyList<LeaveVerificationEntryDto> Items,
    int TotalItems);

public sealed record LeaveVerificationSelectionDto(long DocumentId, string DocumentNo);

public sealed record LeaveVerificationEditFields(
    string LeaveKind, DateOnly LeaveDate, TimeOnly StartTime, decimal LeaveHours, string LeaveReason,
    long LeaveTypeId, bool? HasMedicalCertificate);

public sealed record UpdateLeaveVerificationDocumentRequest(
    LeaveVerificationEditFields Original, LeaveVerificationEditFields Changes,
    IReadOnlyList<LeaveAttachmentUploadDto>? Attachments = null);
