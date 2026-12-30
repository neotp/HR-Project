namespace HrProject.Shared.Models;

public sealed record QBonusPolicyDto(
    long Id, DateOnly EffectiveFrom, decimal LatePerOccurrencePercent,
    int LateGraceMinutes, int LateStepMinutes, decimal LatePerStepPercent,
    decimal AbsentPerDayPercent, decimal SickWithCertificatePercent);

public sealed record SaveQBonusPolicyRequest(
    DateOnly EffectiveFrom, decimal LatePerOccurrencePercent,
    int LateGraceMinutes, int LateStepMinutes, decimal LatePerStepPercent,
    decimal AbsentPerDayPercent, decimal SickWithCertificatePercent);

public sealed record QBonusWaiveReasonDto(
    long Id, string Code, string NameTh, string ApplicableLeaveTypeCode,
    decimal WaivePercentPerDay, int DisplayOrder, bool IsActive);

public sealed record SaveQBonusWaiveReasonRequest(
    string Code, string NameTh, string ApplicableLeaveTypeCode,
    decimal WaivePercentPerDay, int DisplayOrder, bool IsActive);

public sealed record QBonusResultDto(
    long Id, string EmployeeId, string EmployeeName, string Department,
    int Year, int Quarter, DateOnly PeriodStart, DateOnly PeriodEnd,
    int LateOccurrences, int LateMinutes, decimal LateOccurrencePercent,
    decimal LateMinutesPercent, decimal LatePercent, int AbsentMinutes,
    decimal GrossPercent, decimal WaivedPercent, decimal NetPercent,
    int MissingSourceDays,
    string Status, DateTimeOffset CalculatedAt,
    IReadOnlyList<QBonusResultItemDto> Items)
{
    public string EmployeeEnglishName { get; init; } = string.Empty;
}

public sealed record QBonusResultItemDto(
    long Id, string Category, long? SourceId, DateOnly? SourceDate,
    string Description, decimal Quantity, string Unit, decimal RatePercent,
    decimal GrossPercent, decimal WaivedPercent, decimal NetPercent);

public sealed record PayrollDeductionSummaryRow(
    string EmployeeId, string EmployeeName, string EnglishName, string Department,
    int AbsentDays, long AbsentMinutes, int UnpaidLeaveDays, decimal UnpaidLeaveHours,
    string? SupervisorEnglishName = null);
