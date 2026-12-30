using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;

namespace HrProject.Api.Controllers;

public sealed partial class LeaveDocumentsController
{
    [HttpGet("all-list")]
    public async Task<ActionResult<AllLeaveDocumentsListDto>> GetAllDocumentsList(
        [FromQuery] string[]? statuses, CancellationToken cancellationToken)
    {
        var employeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(employeeId) ||
            !await pageAccessService.HasAccess(employeeId, "LEAVE_ALL_DOCUMENTS", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ดูเอกสารการลาของพนักงานทั้งหมด");

        const string sql = """
            WITH approver_aliases AS (
                SELECT employee.id, employee.employee_code,
                       COALESCE(NULLIF(basic.full_name_th, ''), NULLIF(basic.full_name_en, ''),
                           concat_ws(' ', basic.first_name_th, basic.last_name_th), employee.employee_code) AS full_name,
                       regexp_replace(upper(BTRIM(alias.name)), '\s+', ' ', 'g') AS normalized_name
                FROM public.employees employee
                JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
                CROSS JOIN LATERAL (VALUES (basic.full_name_th), (basic.full_name_en),
                    (concat_ws(' ', basic.first_name_th, basic.last_name_th)),
                    (concat_ws(' ', basic.first_name_en, basic.last_name_en))) alias(name)
                WHERE employee.is_active AND NULLIF(BTRIM(alias.name), '') IS NOT NULL
            ), approvers AS (
                SELECT DISTINCT ON (normalized_name) normalized_name, employee_code, full_name
                FROM approver_aliases
                ORDER BY normalized_name, id
            ), comment_counts AS (
                SELECT leave_document_id, count(*)::int AS total
                FROM public.leave_document_comments GROUP BY leave_document_id
            )
            SELECT d.id, d.document_no, d.creator_employee_id, d.creator_name, d.creator_department,
                   COALESCE(approver.employee_code, d.approver_employee_id),
                   COALESCE(approver.full_name, NULLIF(company.leave_approver_name, ''), d.approver_name),
                   t.id, t.code, t.name_th, d.leave_kind, d.leave_date, d.start_time,
                   d.leave_hours, d.leave_reason, d.status, d.created_at, d.has_medical_certificate,
                   COALESCE(comments.total, 0),
                   regexp_replace(COALESCE(NULLIF(BTRIM(basic.full_name_en), ''),
                       concat_ws(' ', NULLIF(BTRIM(basic.first_name_en), ''),
                           NULLIF(BTRIM(basic.last_name_en), ''))), '[[:space:]]+', ' ', 'g')
            FROM public.leave_documents d
            JOIN public.leave_types t ON t.id = d.leave_type_id
            LEFT JOIN public.employees creator ON creator.employee_code = d.creator_employee_id
            LEFT JOIN public.employee_basic_info basic ON basic.employee_id = creator.id
            LEFT JOIN public.employee_company_info company ON creator.is_active AND company.employee_id = creator.id
            LEFT JOIN approvers approver
                ON approver.normalized_name = regexp_replace(upper(BTRIM(company.leave_approver_name)), '\s+', ' ', 'g')
            LEFT JOIN comment_counts comments ON comments.leave_document_id = d.id
            WHERE cardinality(@statuses) = 0 OR d.status = ANY(@statuses)
            ORDER BY d.created_at DESC, d.id DESC;

            SELECT DISTINCT EXTRACT(YEAR FROM leave_date)::int
            FROM public.leave_documents
            ORDER BY 1 DESC
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("statuses", statuses ?? []);

        var documents = new List<LeaveDocumentDto>();
        var availableYears = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            documents.Add(ReadDocument(reader) with
            {
                CommentCount = reader.GetInt32(18),
                CreatorEnglishName = reader.GetString(19)
            });

        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            availableYears.Add(reader.GetInt32(0));

        return Ok(new AllLeaveDocumentsListDto(documents, availableYears));
    }
}
