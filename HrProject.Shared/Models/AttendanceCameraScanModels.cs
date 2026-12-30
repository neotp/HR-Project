namespace HrProject.Shared.Models;

public sealed record AttendanceCameraScanDto(DateTime CapturedAt, string SourceSystem, string? Device);

public sealed record AttendanceCameraScanSearchResult(
    IReadOnlyList<AttendanceCameraScanDto> Scans, bool HasMore);
