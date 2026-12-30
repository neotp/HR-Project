namespace HrProject.Api.Services;

internal static class PendingLeaveApproverSql
{
    internal const string Directory = $"""
        pending_approver_directory AS (
            SELECT e.employee_code, NULLIF(BTRIM(b.email_address), '') AS email,
                   COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                            NULLIF(BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th)), ''),
                            NULLIF(BTRIM(b.full_name_en), ''), e.employee_code) AS full_name,
                   {PageAccessService.ManagerNameAliasesSql} AS names
            FROM public.employees e
            JOIN public.employee_basic_info b ON b.employee_id = e.id
            WHERE e.is_active
        )
        """;

    // The document's assigned approver takes priority. Fall back to a unique Reporting To match.
    internal const string Joins = """
        LEFT JOIN pending_approver_directory pending_stored ON @include_pending_approver
            AND pending_stored.employee_code = d.approver_employee_id
            AND pending_stored.employee_code <> d.creator_employee_id
        LEFT JOIN LATERAL (
            SELECT MIN(candidate.employee_code) AS employee_code, MIN(candidate.email) AS email,
                   MIN(candidate.full_name) AS full_name
            FROM pending_approver_directory candidate
            WHERE @include_pending_approver AND pending_stored.employee_code IS NULL
              AND candidate.employee_code <> d.creator_employee_id
              AND REGEXP_REPLACE(UPPER(BTRIM(COALESCE(creator_company.leave_approver_name, ''))), '\s+', ' ', 'g')
                  = ANY(candidate.names)
            HAVING count(*) = 1
        ) pending_reporting ON TRUE
        """;

    internal const string EmployeeCode = "COALESCE(pending_stored.employee_code, pending_reporting.employee_code)";
    internal const string Name = "COALESCE(pending_stored.full_name, pending_reporting.full_name)";
}
