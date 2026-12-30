using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;

namespace HrProject.Api.Controllers;

public sealed partial class LeaveDocumentsController
{
    [HttpGet("team")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<IReadOnlyList<LeaveTeamMemberDto>>> GetTeam(CancellationToken token)
    {
        var actor = await ResolveAuthenticatedEmployeeId(token);
        if (actor is null || !await pageAccessService.HasAccess(actor, "LEAVE_DOCUMENTS", token)) return Forbid();
        var viewAll = await pageAccessService.CanViewAllTeam(actor, token);
        await using var command = dataSource.CreateCommand($"""
            {LeaveTeamHierarchy.Tree}
            SELECT team.employee_code, team.supervisor_code,
                   COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                            NULLIF(BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th)), ''),
                            NULLIF(BTRIM(b.full_name_en), ''), team.employee_code),
                   COALESCE(team.position_name, ''), COALESCE(team.department, ''),
                   COALESCE(b.profile_image_data LIKE 'data:image/%', FALSE),
                   COALESCE(NULLIF(BTRIM(b.full_name_en), ''),
                            BTRIM(CONCAT_WS(' ', b.first_name_en, b.last_name_en))),
                   team.can_open, team.can_view_attendance
            FROM visible_team team
            LEFT JOIN public.employee_basic_info b ON b.employee_id = team.id
            ORDER BY team.supervisor_code NULLS FIRST, 3, team.employee_code
            """);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("view_all", viewAll);
        await using var reader = await command.ExecuteReaderAsync(token);
        var team = new List<LeaveTeamMemberDto>();
        while (await reader.ReadAsync(token))
            team.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetBoolean(5), reader.GetString(6),
                reader.GetBoolean(7), reader.GetBoolean(8)));
        if (team.Count == 0 || (!viewAll && team.Count < 2)) return Forbid();
        return Ok(viewAll ? BreakReportingCycles(team) : team);
    }

    [HttpGet("team/{employeeCode}/photo")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetTeamPhoto(string employeeCode, CancellationToken token)
    {
        var actor = await ResolveAuthenticatedEmployeeId(token);
        if (actor is null || !await pageAccessService.HasAccess(actor, "LEAVE_DOCUMENTS", token)) return Forbid();
        await using var command = dataSource.CreateCommand($"""
            {LeaveTeamHierarchy.Tree}
            SELECT b.profile_image_data
            FROM visible_team team
            JOIN public.employee_basic_info b ON b.employee_id = team.id
            WHERE team.employee_code = @employee_code
              AND b.profile_image_data LIKE 'data:image/%'
              AND (team.can_open OR EXISTS (SELECT 1 FROM visible_team AS member WHERE member.can_open))
            """);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("view_all", await pageAccessService.CanViewAllTeam(actor, token));
        command.Parameters.AddWithValue("employee_code", employeeCode);
        var photo = (string?)await command.ExecuteScalarAsync(token);
        return photo is null ? NotFound() : Content(photo, "text/plain");
    }

    [HttpGet("team/{employeeCode}/attendance")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<IReadOnlyList<LeaveQuotaCalendarDay>>> GetTeamAttendance(
        string employeeCode, [FromQuery] DateOnly month, CancellationToken token)
    {
        var actor = await ResolveAuthenticatedEmployeeId(token);
        if (actor is null || !await LeaveTeamHierarchy.CanReadAttendance(
            dataSource, pageAccessService, actor, employeeCode, User.HasClaim("auth_source", "LOCAL"), token))
            return Forbid();
        if (!AttendanceCalendarPreview.IsValidMonth(month))
            return BadRequest("กรุณาระบุวันที่ 1 ของเดือนที่ต้องการดู");

        return Ok(await AttendanceCalendarPreview.LoadAsync(dataSource, employeeCode, month, showLeaveType: true, token));
    }

    private async Task<bool> CanReadTeamDocument(long documentId, CancellationToken token)
    {
        var actor = await ResolveAuthenticatedEmployeeId(token);
        return actor is not null &&
            await LeaveTeamHierarchy.CanRead(dataSource, pageAccessService, actor, null, documentId, token);
    }

    private static IReadOnlyList<LeaveTeamMemberDto> BreakReportingCycles(List<LeaveTeamMemberDto> team)
    {
        var members = team.ToDictionary(member => member.EmployeeCode, StringComparer.OrdinalIgnoreCase);
        var checkedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in team)
        {
            var chain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var current = member;
            while (!checkedCodes.Contains(current.EmployeeCode))
            {
                if (!chain.Add(current.EmployeeCode))
                {
                    members[current.EmployeeCode] = current with { SupervisorCode = null };
                    break;
                }
                if (current.SupervisorCode is null || !members.TryGetValue(current.SupervisorCode, out var supervisor)) break;
                current = supervisor;
            }
            checkedCodes.UnionWith(chain);
        }
        return team.Select(member => members[member.EmployeeCode]).ToArray();
    }
}
