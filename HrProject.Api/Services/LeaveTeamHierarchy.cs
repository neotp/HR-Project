using Npgsql;

namespace HrProject.Api.Services;

internal static class LeaveTeamHierarchy
{
    internal const string DirectReports = """
        SELECT child.id, child.employee_code, c.position_name, c.department, c.company_code, c.company_name
        FROM public.employee_company_info c
        JOIN public.employees child ON child.id = c.employee_id AND child.is_active
        WHERE UPPER(BTRIM(c.supervisor_employee_id)) = UPPER(parent.employee_code)
          AND child.id <> parent.id
          AND COALESCE(BTRIM(c.employee_status), '') <> 'ลาออก'
        """;

    internal const string Tree = $"""
        WITH RECURSIVE open_team_page AS (
            SELECT 1 FROM public.application_pages
            WHERE page_key IN ('LEAVE_TEAM_DOCUMENTS', 'ATTENDANCE_TEAM')
              AND is_active AND is_enabled
            LIMIT 1
        ), team_actor AS (
            SELECT employee.id, employee.employee_code, company.position_name, company.department,
                   NOT public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name) AS can_view_attendance
            FROM public.employees employee
            LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
            CROSS JOIN open_team_page
            WHERE employee.employee_code = @actor AND employee.is_active
              AND COALESCE(BTRIM(company.employee_status), '') <> 'ลาออก'
        ), team AS (
            SELECT parent.id, parent.employee_code, NULL::text AS supervisor_code,
                   parent.position_name, parent.department, parent.can_view_attendance, ARRAY[parent.id] AS path
            FROM team_actor parent
            WHERE NOT @view_all
            UNION ALL
            SELECT child.id, child.employee_code, parent.employee_code::text,
                   child.position_name, child.department,
                   NOT public.is_pgs_sales_promoter(child.company_code, child.company_name, child.position_name),
                   parent.path || child.id
            FROM team parent
            CROSS JOIN LATERAL ({DirectReports}) child
            WHERE NOT child.id = ANY(parent.path)
        ), visible_team AS (
            SELECT id, employee_code, supervisor_code, position_name, department,
                   supervisor_code IS NOT NULL AS can_open, can_view_attendance
            FROM team
            UNION ALL
            SELECT employee.id, employee.employee_code, supervisor.employee_code::text,
                   company.position_name, company.department, TRUE,
                   NOT public.is_pgs_sales_promoter(company.company_code, company.company_name, company.position_name)
            FROM public.employees employee
            LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
            LEFT JOIN LATERAL (
                SELECT manager.employee_code
                FROM public.employees manager
                LEFT JOIN public.employee_company_info manager_company ON manager_company.employee_id = manager.id
                WHERE UPPER(manager.employee_code) = UPPER(BTRIM(company.supervisor_employee_id))
                  AND manager.id <> employee.id AND manager.is_active
                  AND COALESCE(BTRIM(manager_company.employee_status), '') <> 'ลาออก'
                ORDER BY manager.id
                LIMIT 1
            ) supervisor ON TRUE
            WHERE @view_all AND employee.is_active
              AND EXISTS (SELECT 1 FROM team_actor)
              AND COALESCE(BTRIM(company.employee_status), '') <> 'ลาออก'
        )
        """;

    public static async Task<bool> CanReadAttendance(
        NpgsqlDataSource dataSource, PageAccessService pageAccess, string actor,
        string employeeCode, bool localLogin, CancellationToken token) =>
        await pageAccess.HasAccess(actor, "ATTENDANCE", token) &&
        (!localLogin || !await pageAccess.HasLocalPgsSalesPromoterAccount(actor, token)) &&
        await CanRead(dataSource, pageAccess, actor, employeeCode, null, token, attendanceView: true);

    public static async Task<bool> CanRead(
        NpgsqlDataSource dataSource, PageAccessService pageAccess, string actor,
        string? employeeCode, long? documentId, CancellationToken token, bool attendanceView = false)
    {
        if (!await pageAccess.HasAccess(actor, "LEAVE_DOCUMENTS", token)) return false;
        await using var command = dataSource.CreateCommand($"""
            {Tree}
            SELECT EXISTS (
                SELECT 1 FROM visible_team
                WHERE can_open AND (NOT @attendance_view OR can_view_attendance) AND employee_code = {(
                    documentId.HasValue
                        ? "(SELECT creator_employee_id FROM public.leave_documents WHERE id = @target)"
                        : "@target")}
            )
            """);
        command.Parameters.AddWithValue("actor", actor);
        command.Parameters.AddWithValue("view_all", await pageAccess.CanViewAllTeam(actor, token));
        command.Parameters.AddWithValue("attendance_view", attendanceView);
        command.Parameters.AddWithValue("target", documentId.HasValue ? (object)documentId.Value : employeeCode!);
        return await command.ExecuteScalarAsync(token) is true;
    }
}
