using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class LeaveDocumentsController
{
    internal const string VerificationPageKey = "LEAVE_VERIFY";
    internal const string VerificationLeaveTypes = "t.code IN ('SICK', 'PERSONAL')";
    internal const string VerificationEligibleStatuses = "d.status NOT IN ('CANCELLED', 'REJECTED')";
    private const string VerificationFilters = """
        AND (cardinality(@leave_types) = 0 OR t.code = ANY(@leave_types))
        AND (cardinality(@statuses) = 0 OR d.status = ANY(@statuses))
        AND (@start_date IS NULL OR d.leave_date >= @start_date)
        AND (@end_date IS NULL OR d.leave_date <= @end_date)
        AND (@search = '' OR strpos(lower(concat_ws(' ', d.document_no,
            d.creator_employee_id, d.creator_name, d.creator_department,
            NULLIF(BTRIM(creator_basic.full_name_en), ''),
            CONCAT_WS(' ', NULLIF(BTRIM(creator_basic.first_name_en), ''), NULLIF(BTRIM(creator_basic.last_name_en), '')),
            t.name_th, d.leave_reason)), lower(@search)) > 0)
        """;

    [HttpGet("verification")]
    public async Task<ActionResult<LeaveVerificationPageDto>> GetVerificationQueue(
        CancellationToken cancellationToken,
        [FromQuery] bool verified = false,
        [FromQuery] string? search = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10,
        [FromQuery] string[]? leaveTypes = null,
        [FromQuery] string[]? statuses = null,
        [FromQuery] DateOnly? startDate = null,
        [FromQuery] DateOnly? endDate = null)
    {
        if (await GetVerificationReviewer(cancellationToken) is null)
            return StatusCode(StatusCodes.Status403Forbidden);
        if (page < 1 || pageSize is < 1 or > 50 || search?.Length > 200 ||
            leaveTypes?.Length > 2 || statuses?.Length > 6)
            return BadRequest();

        const string sql = $"""
            WITH matching AS
            (
                SELECT d.id, d.leave_date
                FROM public.leave_documents d
                JOIN public.leave_types t ON t.id = d.leave_type_id
                LEFT JOIN public.employees creator ON creator.employee_code=d.creator_employee_id
                LEFT JOIN public.employee_basic_info creator_basic ON creator_basic.employee_id=creator.id
                LEFT JOIN public.leave_document_verifications v ON v.leave_document_id = d.id
                WHERE {VerificationLeaveTypes}
                  AND (v.leave_document_id IS NOT NULL) = @verified
                  AND (@verified OR {VerificationEligibleStatuses})
                  {VerificationFilters}
            ),
            page_items AS
            (
                SELECT id
                FROM matching
                ORDER BY leave_date DESC, id DESC
                LIMIT @page_size OFFSET @offset
            )
            SELECT totals.item_count, d.id, d.document_no, d.creator_employee_id,
                   d.creator_name, d.creator_department, t.name_th, d.leave_date,
                   d.start_time, d.leave_hours, d.leave_reason, d.status,
                   d.has_medical_certificate, v.verified_by_employee_id,
                   v.verified_by_name, v.verified_at,
                   (SELECT count(*)::integer FROM public.leave_document_comments c
                    WHERE c.leave_document_id = d.id), t.code,
                   d.approver_name, d.created_at, d.leave_kind, d.leave_type_id
            FROM (SELECT count(*)::integer AS item_count FROM matching) totals
            LEFT JOIN page_items ON TRUE
            LEFT JOIN public.leave_documents d ON d.id = page_items.id
            LEFT JOIN public.leave_types t ON t.id = d.leave_type_id
            LEFT JOIN public.leave_document_verifications v ON v.leave_document_id = d.id
            ORDER BY d.leave_date DESC, d.id DESC
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("verified", verified);
        AddVerificationFilters(command, search, leaveTypes, statuses, startDate, endDate);
        command.Parameters.AddWithValue("page_size", pageSize);
        command.Parameters.AddWithValue("offset", (page - 1L) * pageSize);

        var rows = new List<LeaveVerificationEntryDto>();
        var totalItems = 0;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            totalItems = reader.GetInt32(0);
            if (reader.IsDBNull(1))
                break;

            rows.Add(new LeaveVerificationEntryDto(
                reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6),
                reader.GetFieldValue<DateOnly>(7), reader.GetFieldValue<TimeOnly>(8),
                reader.GetDecimal(9), reader.GetString(10), reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetBoolean(12),
                reader.IsDBNull(13) ? null : ReadVerificationReceipt(reader, 13),
                reader.GetInt32(16))
            {
                LeaveTypeCode = reader.GetString(17),
                ApproverName = reader.IsDBNull(18) ? null : reader.GetString(18),
                CreatedAt = reader.GetFieldValue<DateTimeOffset>(19),
                LeaveKind = reader.GetString(20),
                LeaveTypeId = reader.GetInt64(21)
            });
        }
        return Ok(new LeaveVerificationPageDto(rows, totalItems));
    }

    [HttpGet("verification/selection")]
    public async Task<ActionResult<List<LeaveVerificationSelectionDto>>> GetVerificationSelection(
        CancellationToken cancellationToken,
        [FromQuery] string? search = null,
        [FromQuery] string[]? leaveTypes = null,
        [FromQuery] string[]? statuses = null,
        [FromQuery] DateOnly? startDate = null,
        [FromQuery] DateOnly? endDate = null)
    {
        if (await GetVerificationReviewer(cancellationToken) is null)
            return StatusCode(StatusCodes.Status403Forbidden);
        if (search?.Length > 200 || leaveTypes?.Length > 2 || statuses?.Length > 6)
            return BadRequest();

        const string sql = $"""
            SELECT d.id, d.document_no
            FROM public.leave_documents d
            JOIN public.leave_types t ON t.id = d.leave_type_id
            LEFT JOIN public.employees creator ON creator.employee_code=d.creator_employee_id
            LEFT JOIN public.employee_basic_info creator_basic ON creator_basic.employee_id=creator.id
            WHERE {VerificationLeaveTypes}
              AND {VerificationEligibleStatuses}
              AND NOT EXISTS (SELECT 1 FROM public.leave_document_verifications v
                              WHERE v.leave_document_id = d.id)
              {VerificationFilters}
            """;
        await using var command = dataSource.CreateCommand(sql);
        AddVerificationFilters(command, search, leaveTypes, statuses, startDate, endDate);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var documents = new List<LeaveVerificationSelectionDto>();
        while (await reader.ReadAsync(cancellationToken))
            documents.Add(new(reader.GetInt64(0), reader.GetString(1)));
        return Ok(documents);
    }

    [HttpPost("verification/bulk")]
    public async Task<ActionResult<List<long>>> VerifyDocuments(
        [FromBody] long[] documentIds, CancellationToken cancellationToken)
    {
        var reviewer = await GetVerificationReviewer(cancellationToken);
        if (reviewer is null)
            return StatusCode(StatusCodes.Status403Forbidden);
        if (documentIds.Length is < 1 or > 200)
            return BadRequest();

        const string sql = $"""
            WITH eligible AS
            (
                SELECT d.id
                FROM public.leave_documents d
                JOIN public.leave_types t ON t.id = d.leave_type_id
                WHERE d.id = ANY(@ids) AND {VerificationLeaveTypes} AND {VerificationEligibleStatuses}
                ORDER BY d.id
                FOR SHARE OF d
            ),
            saved AS
            (
                INSERT INTO public.leave_document_verifications
                    (leave_document_id, verified_by_employee_id, verified_by_name)
                SELECT eligible.id, @reviewer,
                       COALESCE(NULLIF(basic.full_name_th, ''), NULLIF(basic.full_name_en, ''), @reviewer)
                FROM eligible
                LEFT JOIN public.employees employee ON employee.employee_code = @reviewer
                LEFT JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
                ORDER BY eligible.id
                ON CONFLICT (leave_document_id) DO NOTHING
                RETURNING leave_document_id
            )
            SELECT id FROM eligible
            """;
        // A conflict means the document was already verified. Return those IDs as successes too.
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("ids", documentIds);
        command.Parameters.AddWithValue("reviewer", reviewer);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var verifiedIds = new List<long>();
        while (await reader.ReadAsync(cancellationToken))
            verifiedIds.Add(reader.GetInt64(0));
        return Ok(verifiedIds);
    }

    private static void AddVerificationFilters(
        NpgsqlCommand command, string? search, string[]? leaveTypes, string[]? statuses,
        DateOnly? startDate, DateOnly? endDate)
    {
        command.Parameters.AddWithValue("search", search?.Trim() ?? string.Empty);
        command.Parameters.AddWithValue("leave_types", leaveTypes ?? Array.Empty<string>());
        command.Parameters.AddWithValue("statuses", statuses ?? Array.Empty<string>());
        command.Parameters.AddWithValue("start_date", NpgsqlTypes.NpgsqlDbType.Date, (object?)startDate ?? DBNull.Value);
        command.Parameters.AddWithValue("end_date", NpgsqlTypes.NpgsqlDbType.Date, (object?)endDate ?? DBNull.Value);
    }

    [HttpPost("{id:long}/verification")]
    public async Task<ActionResult<LeaveVerificationReceiptDto>> VerifyDocument(
        long id, CancellationToken cancellationToken)
    {
        var reviewer = await GetVerificationReviewer(cancellationToken);
        if (reviewer is null)
            return StatusCode(StatusCodes.Status403Forbidden);

        const string insertSql = $"""
            INSERT INTO public.leave_document_verifications
                (leave_document_id, verified_by_employee_id, verified_by_name)
            SELECT d.id, @reviewer,
                   COALESCE(NULLIF(basic.full_name_th, ''), NULLIF(basic.full_name_en, ''), @reviewer)
            FROM public.leave_documents d
            JOIN public.leave_types t ON t.id = d.leave_type_id
            LEFT JOIN public.employees employee ON employee.employee_code = @reviewer
            LEFT JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
            WHERE d.id = @id AND {VerificationLeaveTypes} AND {VerificationEligibleStatuses}
            FOR SHARE OF d
            ON CONFLICT (leave_document_id) DO NOTHING
            RETURNING verified_by_employee_id, verified_by_name, verified_at
            """;
        await using (var command = dataSource.CreateCommand(insertSql))
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("reviewer", reviewer);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
                return Ok(ReadVerificationReceipt(reader, 0));
        }

        // A retry or another reviewer can have already saved this receipt.
        const string receiptSql = $"""
            SELECT v.verified_by_employee_id, v.verified_by_name, v.verified_at
            FROM public.leave_document_verifications v
            JOIN public.leave_documents d ON d.id = v.leave_document_id
            JOIN public.leave_types t ON t.id = d.leave_type_id
            WHERE d.id = @id AND {VerificationLeaveTypes}
            """;
        await using var receiptCommand = dataSource.CreateCommand(receiptSql);
        receiptCommand.Parameters.AddWithValue("id", id);
        await using var receiptReader = await receiptCommand.ExecuteReaderAsync(cancellationToken);
        return await receiptReader.ReadAsync(cancellationToken)
            ? Ok(ReadVerificationReceipt(receiptReader, 0))
            : NotFound();
    }

    [HttpPut("{id:long}/verification/document")]
    [RequestSizeLimit(AttachmentRequestLimit)]
    public async Task<IActionResult> UpdateVerificationDocument(
        long id, UpdateLeaveVerificationDocumentRequest request, CancellationToken cancellationToken)
    {
        var reviewer = await GetVerificationReviewer(cancellationToken);
        if (reviewer is null || !await actionPermissionService.HasPermission(
                reviewer, VerificationPageKey, "EDIT_DOCUMENT", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์แก้ไขใบลาจากหน้า Verify");

        if (request.Changes is not { } changes || request.Original is null || changes.LeaveDate == default ||
            !IsValid(changes.LeaveTypeId, changes.LeaveKind, changes.LeaveHours, changes.LeaveReason))
            return BadRequest("กรุณากรอกข้อมูลการลาให้ครบถ้วน");

        var attachmentError = ValidateAttachments(request.Attachments);
        if (attachmentError is not null)
            return BadRequest(attachmentError);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string currentSql = $"""
            SELECT d.leave_type_id, t.name_th, d.creator_employee_id, d.leave_kind, d.leave_date,
                   d.start_time, d.leave_hours, d.leave_reason, d.has_medical_certificate, t.code,
                   COALESCE(NULLIF(b.full_name_th, ''), NULLIF(b.full_name_en, ''), @reviewer)
            FROM public.leave_documents d
            JOIN public.leave_types t ON t.id = d.leave_type_id
            LEFT JOIN public.employees e ON e.employee_code = @reviewer
            LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
            WHERE d.id = @id AND {VerificationLeaveTypes} AND d.status IN ('PENDING_APPROVAL', 'APPROVED')
            FOR UPDATE OF d
            """;
        LeaveTypeDetails currentType;
        string employeeId;
        string reviewerName;
        LeaveVerificationEditFields current;
        await using (var command = new NpgsqlCommand(currentSql, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("reviewer", reviewer);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return Conflict("แก้ไขได้เฉพาะใบลาในหน้า Verify ที่รออนุมัติหรืออนุมัติแล้ว");
            currentType = new(reader.GetString(9), reader.GetString(1));
            employeeId = reader.GetString(2);
            current = new(reader.GetString(3), reader.GetFieldValue<DateOnly>(4),
                reader.GetFieldValue<TimeOnly>(5), reader.GetDecimal(6), reader.GetString(7),
                reader.GetInt64(0), reader.IsDBNull(8) ? null : reader.GetBoolean(8));
            reviewerName = reader.GetString(10);
        }

        if (request.Original != current)
            return Conflict("ข้อมูลใบลาเปลี่ยนแล้ว กรุณาเปิดเอกสารใหม่ก่อนแก้ไข");

        await using (var command = new NpgsqlCommand("""
            SELECT EXISTS (SELECT 1 FROM public.leave_cancel_requests
                           WHERE leave_document_id = @id AND status = 'PENDING')
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
                return Conflict("ใบลานี้มีคำขอยกเลิกที่ยังรอพิจารณา");
        }

        var typeChanged = current.LeaveTypeId != changes.LeaveTypeId;
        var requestedType = typeChanged
            ? await FindLeaveType(connection, changes.LeaveTypeId, cancellationToken)
            : currentType;
        if (requestedType is null)
            return BadRequest("ไม่พบประเภทการลาที่เปิดใช้งาน");

        var isSickLeave = requestedType.Code == "SICK";
        if (isSickLeave && changes.HasMedicalCertificate is null)
            return BadRequest("กรุณาระบุว่ามีใบรับรองแพทย์หรือไม่");

        changes = changes with
        {
            LeaveReason = changes.LeaveReason.Trim(),
            HasMedicalCertificate = isSickLeave ? changes.HasMedicalCertificate : null
        };
        var attachments = request.Attachments ?? [];
        var fieldsChanged = changes != current;
        if (!fieldsChanged && attachments.Count == 0)
            return NoContent();

        if (changes.LeaveKind != current.LeaveKind || changes.LeaveDate != current.LeaveDate)
        {
            var timingError = ValidateLeaveKindDate(changes.LeaveKind, changes.LeaveDate);
            if (timingError is not null)
                return BadRequest(timingError);
        }
        if (typeChanged || changes.LeaveDate != current.LeaveDate || changes.LeaveHours != current.LeaveHours)
        {
            var dateError = ValidateRetroactiveLimit(changes.LeaveDate, LeaveDateRules.BangkokToday);
            if (dateError is not null)
                return BadRequest(dateError);
            var eligibilityError = await ValidateLeaveTypeEligibility(connection, employeeId, requestedType.Code,
                [(changes.LeaveDate, changes.LeaveHours)], cancellationToken, transaction);
            if (eligibilityError is not null)
                return BadRequest(eligibilityError);
            var quotaError = await ValidateQuotaAvailability(connection, transaction, employeeId,
                changes.LeaveTypeId, changes.LeaveDate, changes.LeaveHours, id, cancellationToken);
            if (quotaError is not null)
                return Conflict(quotaError);
        }

        if (fieldsChanged)
        {
            await using var command = new NpgsqlCommand("""
                UPDATE public.leave_documents
                SET leave_type_id = @type, leave_kind = @kind, leave_date = @date, start_time = @time,
                    leave_hours = @hours, leave_reason = @reason, has_medical_certificate = @certificate
                WHERE id = @id
                """, connection, transaction);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("type", changes.LeaveTypeId);
            command.Parameters.AddWithValue("kind", changes.LeaveKind);
            command.Parameters.AddWithValue("date", changes.LeaveDate);
            command.Parameters.AddWithValue("time", changes.StartTime);
            command.Parameters.AddWithValue("hours", changes.LeaveHours);
            command.Parameters.AddWithValue("reason", changes.LeaveReason);
            command.Parameters.Add(new NpgsqlParameter<bool?>("certificate", changes.HasMedicalCertificate));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var attachment in attachments)
        {
            await InsertAttachment(connection, transaction, id, attachment, reviewer,
                editRequestId: null, cancellationToken);
        }

        if (typeChanged || changes.HasMedicalCertificate != current.HasMedicalCertificate ||
            (changes.HasMedicalCertificate == true && changes.LeaveDate != current.LeaveDate))
        {
            await ApplyDefaultBonusDeduction(connection, transaction, id, force: typeChanged, cancellationToken);
        }

        var fields = DescribeChangedFields(current.LeaveTypeId, currentType.Name, current.LeaveKind,
            current.LeaveDate, current.StartTime, current.LeaveHours, changes.LeaveTypeId, requestedType.Name,
            changes.LeaveKind, changes.LeaveDate, changes.StartTime, changes.LeaveHours);
        if (current.LeaveReason != changes.LeaveReason)
            fields.Add($"เหตุผลการลา \"{current.LeaveReason}\" → \"{changes.LeaveReason}\"");
        if (current.HasMedicalCertificate != changes.HasMedicalCertificate)
            fields.Add($"ใบรับรองแพทย์จาก {MedicalCertificateText(current.HasMedicalCertificate)} เป็น {MedicalCertificateText(changes.HasMedicalCertificate)}");
        if (attachments.Count > 0)
            fields.Add($"เพิ่มไฟล์แนบ {attachments.Count} ไฟล์");

        await InsertHistory(connection, transaction, id, "EDIT", $"แก้ไข: {string.Join(", ", fields)}",
            reviewer, reviewerName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (fieldsChanged)
            await SyncCalendarSafely(id);
        return NoContent();
    }

    private async Task<string?> GetVerificationReviewer(CancellationToken cancellationToken)
    {
        var employeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        return employeeId is not null &&
               await pageAccessService.HasAccess(employeeId, VerificationPageKey, cancellationToken)
            ? employeeId
            : null;
    }

    private async Task<bool> CanAccessVerificationAttachments(long id, CancellationToken cancellationToken)
    {
        if (await GetVerificationReviewer(cancellationToken) is null)
            return false;

        const string sql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM public.leave_documents d
                JOIN public.leave_types t ON t.id = d.leave_type_id
                WHERE d.id = @id AND {VerificationLeaveTypes}
            )
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static LeaveVerificationReceiptDto ReadVerificationReceipt(NpgsqlDataReader reader, int start) =>
        new(reader.GetString(start), reader.GetString(start + 1), reader.GetFieldValue<DateTimeOffset>(start + 2));
}
