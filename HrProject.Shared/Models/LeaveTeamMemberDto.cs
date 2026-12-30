namespace HrProject.Shared.Models;

public sealed record LeaveTeamMemberDto(
    string EmployeeCode, string? SupervisorCode, string Name, string Position, string Department,
    bool HasProfilePhoto = false, string EnglishName = "", bool? CanOpenDetails = null,
    bool CanViewAttendance = true);
