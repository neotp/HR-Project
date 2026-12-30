namespace HrProject.Shared.Models;

public sealed record MasterDataCategoryDto(
    string Code,
    string Name,
    int DisplayOrder,
    bool IsLeaveType = false,
    bool IsAttendanceEventType = false);

public sealed record MasterDataItemDto(
    long Id,
    string CategoryCode,
    string ItemCode,
    string NameTh,
    string? NameEn,
    int DisplayOrder,
    bool IsActive,
    long? ParentItemId,
    string? ParentItemName,
    DateTimeOffset UpdatedAt)
{
    public long? GrandparentItemId { get; init; }
    public string? GrandparentItemName { get; init; }
}

public sealed record SaveMasterDataItemRequest(
    string CategoryCode,
    string ItemCode,
    string NameTh,
    string? NameEn,
    int DisplayOrder,
    bool IsActive,
    long? ParentItemId = null);

public sealed record LeaveTypeMasterDto(
    long Id,
    string Code,
    string NameTh,
    decimal DefaultHours,
    bool DefaultBonusDeductionEnabled,
    decimal DefaultBonusDeductionPercent,
    bool IsActive,
    DateTimeOffset UpdatedAt);

public sealed record SaveLeaveTypeMasterRequest(
    string Code,
    string NameTh,
    decimal DefaultHours,
    bool DefaultBonusDeductionEnabled,
    decimal DefaultBonusDeductionPercent,
    bool IsActive);

public sealed record AttendanceEventTypeMasterDto(
    long Id,
    string Code,
    string NameTh,
    string? NameEn,
    bool CountsAsWorkTime,
    int DisplayOrder,
    bool IsActive,
    DateTimeOffset UpdatedAt,
    bool AllowCoverageWithOfficeScan = false);

public sealed record SaveAttendanceEventTypeMasterRequest(
    string Code,
    string NameTh,
    string? NameEn,
    bool CountsAsWorkTime,
    int DisplayOrder,
    bool IsActive,
    bool? AllowCoverageWithOfficeScan = null);

public sealed record WorkScheduleDayDto(
    int IsoDayOfWeek,
    TimeOnly StartTime,
    TimeOnly EndTime,
    TimeOnly BreakStartTime,
    TimeOnly BreakEndTime);

public sealed record WorkScheduleMasterDto(
    long Id,
    string Code,
    string NameTh,
    string? NameEn,
    int DisplayOrder,
    bool IsActive,
    DateOnly EffectiveFrom,
    IReadOnlyList<WorkScheduleDayDto> Days,
    DateTimeOffset UpdatedAt,
    bool TreatEightHourLeaveAsFullDay = false);

public sealed record SaveWorkScheduleMasterRequest(
    string Code,
    string NameTh,
    string? NameEn,
    int DisplayOrder,
    bool IsActive,
    DateOnly EffectiveFrom,
    IReadOnlyList<WorkScheduleDayDto> Days,
    bool TreatEightHourLeaveAsFullDay = false);
