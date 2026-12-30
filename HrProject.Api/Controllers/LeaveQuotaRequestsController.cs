using System.IO.Compression;
using System.Security.Claims;
using System.Text.Json;
using HrProject.Shared.Models;
using HrProject.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/leave-quota-requests")]
[Authorize(Policy = "HrApiScope")]
public sealed partial class LeaveQuotaRequestsController(
    NpgsqlDataSource dataSource,
    PageAccessService pageAccessService,
    PageActionPermissionService actionPermissionService,
    WorkflowEmailNotificationService workflowNotificationService,
    ILogger<LeaveQuotaRequestsController> logger) : ControllerBase
{
    private const string AttachmentListSql = """
        (SELECT jsonb_agg(jsonb_build_object('Id', attachment.id, 'FileName', attachment.original_file_name)
                          ORDER BY attachment.id)
         FROM public.leave_quota_request_attachments attachment
         WHERE attachment.leave_quota_request_id = r.id)
        """;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<LeaveQuotaRequestDto>>> GetAll(
        [FromQuery] string? employeeId,
        [FromQuery] string? status,
        CancellationToken cancellationToken)
    {
        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId) ||
            !await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();

        var canViewOtherAttachments = await CanViewOtherAttachments(actorEmployeeId, cancellationToken);
        const string sql = $"""
            SELECT r.id, r.request_no, r.employee_id, r.leave_type_id,
                   t.name_th, r.quota_year, r.requested_hours,
                   r.approved_hours, r.request_reason, r.status, r.requested_by_name,
                   r.requested_at, r.requested_by,
                   (SELECT COUNT(*)::int FROM public.leave_quota_request_comments comment
                    WHERE comment.leave_quota_request_id=r.id AND comment.is_active=TRUE),
                   COALESCE(r.document_id, r.id),
                   CASE WHEN r.document_id IS NULL AND
                        (@can_view_others OR UPPER(r.requested_by) = UPPER(@actor))
                        THEN {AttachmentListSql} END,
                   CASE WHEN review.action = 'CHECK' THEN review.action_by_name END,
                   CASE WHEN review.action = 'CHECK' THEN review.action_at END
            FROM public.leave_quota_requests r
            JOIN public.leave_types t ON t.id = r.leave_type_id
            LEFT JOIN LATERAL (
                SELECT action, action_by_name, action_at
                FROM public.leave_quota_request_history
                WHERE leave_quota_request_id = r.id AND action IN ('CHECK', 'UNCHECK')
                ORDER BY id DESC
                LIMIT 1
            ) review ON r.document_id IS NULL
            WHERE (@employee_id IS NULL OR EXISTS (
                       SELECT FROM public.leave_quota_requests item
                       WHERE item.employee_id = @employee_id
                         AND COALESCE(item.document_id, item.id) = COALESCE(r.document_id, r.id)
                   ))
              AND (@status IS NULL OR r.status = @status)
            ORDER BY r.requested_at DESC, COALESCE(r.document_id, r.id) DESC, r.id
            """;

        var result = new List<(long DocumentId, LeaveQuotaRequestDto Request)>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<string?>("employee_id", employeeId));
        command.Parameters.Add(new NpgsqlParameter<string?>("status", status));
        command.Parameters.AddWithValue("actor", actorEmployeeId);
        command.Parameters.AddWithValue("can_view_others", canViewOtherAttachments);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var request = new LeaveQuotaRequestDto(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetInt16(5),
                reader.GetDecimal(6),
                reader.IsDBNull(7) ? null : reader.GetDecimal(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetString(10),
                reader.GetFieldValue<DateTimeOffset>(11))
                {
                    RequestedBy = reader.GetString(12),
                    CommentCount = reader.GetInt32(13),
                    Attachments = ReadAttachments(reader, 15),
                    Check = reader.IsDBNull(17) ? null :
                        new LeaveQuotaCheckDto(reader.GetString(16), reader.GetFieldValue<DateTimeOffset>(17))
                };
            result.Add((reader.GetInt64(14), request));
        }

        return Ok(result.GroupBy(row => row.DocumentId)
            .Select(group => BuildDocument(group.Select(row => row.Request).OrderBy(row => row.Id).ToList()))
            .ToList());
    }

    private static LeaveQuotaRequestDto BuildDocument(IReadOnlyList<LeaveQuotaRequestDto> rows) =>
        rows.Count == 1 ? rows[0] : rows[0] with
        {
            Items = rows.Select(row => row with { RequestNo = rows[0].RequestNo, Attachments = [], Check = null }).ToList(),
            RequestedHours = rows.Sum(row => row.RequestedHours),
            ApprovedHours = rows.Any(row => row.ApprovedHours.HasValue) ? rows.Sum(row => row.ApprovedHours ?? 0) : null
        };

    [HttpGet("{id:long}/attachment")]
    [HttpGet("{id:long}/attachments/{attachmentId:long}")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> DownloadAttachment(long id, [FromRoute] long? attachmentId, CancellationToken cancellationToken)
    {
        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId) ||
            !await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();

        await using var command = dataSource.CreateCommand("""
            SELECT attachment.original_file_name, attachment.content_type, attachment.file_content
            FROM public.leave_quota_request_attachments attachment
            JOIN public.leave_quota_requests request ON request.id = attachment.leave_quota_request_id
            WHERE request.id = @id AND request.document_id IS NULL
              AND (@can_view_others OR UPPER(request.requested_by) = UPPER(@actor))
              AND (@attachment_id IS NULL OR attachment.id = @attachment_id)
            ORDER BY attachment.id
            LIMIT 1
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.Add(new NpgsqlParameter<long?>("attachment_id", NpgsqlDbType.Bigint) { TypedValue = attachmentId });
        command.Parameters.AddWithValue("actor", actorEmployeeId);
        command.Parameters.AddWithValue("can_view_others", await CanViewOtherAttachments(actorEmployeeId, cancellationToken));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return NotFound();

        return File(reader.GetFieldValue<byte[]>(2), reader.GetString(1), reader.GetString(0));
    }

    private async Task<bool> CanViewOtherAttachments(string employeeId, CancellationToken cancellationToken)
    {
        var actions = await actionPermissionService.GetAllowedActions(employeeId, "LEAVE_REQUEST_QUOTA", cancellationToken);
        return actions.Contains("VIEW_ALL") || actions.Contains("APPROVE") ||
            actions.Contains("REJECT") || actions.Contains("CHECK");
    }

    [HttpGet("{id:long}/comments")]
    public async Task<ActionResult<IReadOnlyList<LeaveQuotaRequestCommentDto>>> GetComments(
        long id, CancellationToken cancellationToken)
    {
        var accessError = await ValidateCommentReadAccess(id, cancellationToken);
        if (accessError is not null) return accessError;

        const string sql = """
            SELECT id, leave_quota_request_id, comment_text, commented_by,
                   commented_by_name, commented_at
            FROM public.leave_quota_request_comments
            WHERE leave_quota_request_id = @id AND is_active = TRUE
            ORDER BY commented_at, id
            """;
        var result = new List<LeaveQuotaRequestCommentDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new LeaveQuotaRequestCommentDto(
                reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5)));
        await reader.DisposeAsync();
        for (var index = 0; index < result.Count; index++)
            result[index] = result[index] with { Attachments = await LoadCommentAttachments(result[index].Id,cancellationToken) };
        return Ok(result);
    }

    [HttpPost("{id:long}/comments")]
    public async Task<ActionResult<LeaveQuotaRequestCommentDto>> AddComment(
        long id, [FromBody] AddLeaveQuotaRequestCommentRequest request,
        CancellationToken cancellationToken)
    {
        var accessError = await ValidateCommentWriteAccess(id, cancellationToken);
        if (accessError is not null) return accessError;

        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId)) return Forbid();
        var commentText = request.CommentText?.Trim();
        if (string.IsNullOrWhiteSpace(commentText))
            return BadRequest("กรุณากรอกความคิดเห็น");
        if (commentText.Length > 4000)
            return BadRequest("ความคิดเห็นต้องไม่เกิน 4,000 ตัวอักษร");
        var attachmentError=ValidateCommentAttachments(request.Attachments);
        if(attachmentError is not null)return BadRequest(attachmentError);
        var actorName = await GetEmployeeName(actorEmployeeId, cancellationToken);

        const string sql = """
            INSERT INTO public.leave_quota_request_comments
                (leave_quota_request_id, comment_text, commented_by, commented_by_name)
            VALUES (@request_id, @comment_text, @commented_by, @commented_by_name)
            RETURNING id, commented_at
            """;
        long commentId;
        DateTimeOffset commentedAt;
        await using (var command = dataSource.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("request_id", id);
            command.Parameters.AddWithValue("comment_text", commentText);
            command.Parameters.AddWithValue("commented_by", actorEmployeeId);
            command.Parameters.AddWithValue("commented_by_name", actorName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            commentId = reader.GetInt64(0);
            commentedAt = reader.GetFieldValue<DateTimeOffset>(1);
        }

        foreach(var attachment in request.Attachments??[])
        {
            await using var attachmentCommand=dataSource.CreateCommand("""
                INSERT INTO public.leave_quota_request_comment_attachments
                    (leave_quota_request_comment_id,original_file_name,content_type,file_size_bytes,file_content)
                VALUES (@comment_id,@name,@type,@size,@content)
                """);
            attachmentCommand.Parameters.AddWithValue("comment_id",commentId);
            attachmentCommand.Parameters.AddWithValue("name",Path.GetFileName(attachment.FileName));
            attachmentCommand.Parameters.AddWithValue("type",attachment.ContentType.ToLowerInvariant());
            attachmentCommand.Parameters.AddWithValue("size",(long)attachment.Content.Length);
            attachmentCommand.Parameters.Add("content",NpgsqlDbType.Bytea).Value=attachment.Content;
            await attachmentCommand.ExecuteNonQueryAsync(cancellationToken);
        }

        return Ok(new LeaveQuotaRequestCommentDto(commentId, id, commentText,
            actorEmployeeId, actorName, commentedAt)
        { Attachments=await LoadCommentAttachments(commentId,cancellationToken) });
    }

    [HttpGet("{id:long}/comments/{commentId:long}/attachments/{attachmentId:long}/preview")]
    public async Task<IActionResult> PreviewCommentAttachment(long id,long commentId,long attachmentId,CancellationToken cancellationToken)
    {
        var accessError=await ValidateCommentReadAccess(id,cancellationToken);
        if(accessError is not null)return accessError;
        await using var command=dataSource.CreateCommand("""
            SELECT attachment.content_type,attachment.file_content
            FROM public.leave_quota_request_comment_attachments attachment
            JOIN public.leave_quota_request_comments comment ON comment.id=attachment.leave_quota_request_comment_id
            WHERE comment.leave_quota_request_id=@id AND comment.id=@comment_id AND attachment.id=@attachment_id
            """);
        command.Parameters.AddWithValue("id",id);command.Parameters.AddWithValue("comment_id",commentId);command.Parameters.AddWithValue("attachment_id",attachmentId);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)?File((byte[])reader[1],reader.GetString(0)):NotFound();
    }

    [HttpPost]
    public async Task<ActionResult<LeaveQuotaRequestDto>> Create(
        CreateLeaveQuotaRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.EmployeeId) ||
            request.LeaveTypeId <= 0 ||
            request.QuotaYear is < 2000 or > 2200 ||
            request.RequestedHours <= 0 ||
            string.IsNullOrWhiteSpace(request.RequestedBy))
        {
            return BadRequest("กรุณากรอกข้อมูลคำขอเพิ่มโควต้าให้ครบถ้วน");
        }

        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId) ||
            !await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();
        if (!string.Equals(actorEmployeeId, request.RequestedBy, StringComparison.OrdinalIgnoreCase))
            return Forbid();
        if (!await AreDirectReports(actorEmployeeId, [request.EmployeeId.Trim()], cancellationToken))
            return BadRequest("เลือกขอวันลาเพิ่มได้เฉพาะพนักงานที่มี Boss หรือ Reporting To (Leave Approve) เป็นคุณ");

        var attachmentError = ValidateAttachments(request.Attachment, request.Attachments, out var attachments);
        if (attachmentError is not null) return BadRequest(attachmentError);

        var actorName = await GetEmployeeName(actorEmployeeId, cancellationToken);
        var reason = request.RequestReason?.Trim() ?? string.Empty;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string insertSql = """
            INSERT INTO public.leave_quota_requests
                (request_no, employee_id, leave_type_id, quota_year,
                 requested_hours, request_reason, requested_by,
                 requested_by_name)
            VALUES
                (@temporary_no, @employee_id, @leave_type_id, @quota_year,
                 @requested_hours, @reason, @requested_by,
                 @requested_by_name)
            RETURNING id
            """;

        long id;
        try
        {
            await using var command = new NpgsqlCommand(insertSql, connection, transaction);
            command.Parameters.AddWithValue("temporary_no", $"TMP-{Guid.NewGuid():N}"[..30]);
            command.Parameters.AddWithValue("employee_id", request.EmployeeId.Trim());
            command.Parameters.AddWithValue("leave_type_id", request.LeaveTypeId);
            command.Parameters.AddWithValue("quota_year", request.QuotaYear);
            command.Parameters.AddWithValue("requested_hours", request.RequestedHours);
            command.Parameters.AddWithValue("reason", reason);
            command.Parameters.AddWithValue("requested_by", actorEmployeeId);
            command.Parameters.AddWithValue("requested_by_name", actorName);
            id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("มีคำขอเพิ่มโควต้าประเภทนี้ที่รออนุมัติอยู่แล้ว");
        }

        var requestNo = $"LQR-{request.QuotaYear}-{id:000000}";
        await using (var command = new NpgsqlCommand(
            "UPDATE public.leave_quota_requests SET request_no = @request_no WHERE id = @id",
            connection,
            transaction))
        {
            command.Parameters.AddWithValue("request_no", requestNo);
            command.Parameters.AddWithValue("id", id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        const string historySql = """
            INSERT INTO public.leave_quota_request_history
                (leave_quota_request_id, action, details_text,
                 action_by, action_by_name)
            VALUES
                (@request_id, 'CREATE_REQUEST', @details,
                 @action_by, @action_by_name)
            """;
        await using (var command = new NpgsqlCommand(historySql, connection, transaction))
        {
            command.Parameters.AddWithValue("request_id", id);
            command.Parameters.AddWithValue(
                "details",
                BuildCreationDetails(request.RequestedHours, reason));
            command.Parameters.AddWithValue("action_by", actorEmployeeId);
            command.Parameters.AddWithValue("action_by_name", actorName);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var attachment in attachments)
            await SaveAttachment(id, attachment, connection, transaction, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        var notification = $"เลขที่คำขอ {requestNo}\nผู้ขอ: {actorName}\nจำนวน: {request.RequestedHours:0.##} ชั่วโมง";
        if (reason.Length > 0)
            notification += $"\nเหตุผล: {reason}";
        await SendNotificationSafely(actorEmployeeId, "มีคำขอเพิ่มโควต้าวันลารอตรวจสอบ", notification);
        var created = await FindById(id, cancellationToken);
        return CreatedAtAction(nameof(GetAll), created);
    }

    [HttpPost("batch")]
    public async Task<ActionResult<IReadOnlyList<LeaveQuotaRequestDto>>> CreateBatch(
        CreateMultiEmployeeLeaveQuotaRequest request,
        CancellationToken cancellationToken)
    {
        var employeeRequests = request.Employees?
            .Where(item => !string.IsNullOrWhiteSpace(item.EmployeeId))
            .Select(item => new LeaveQuotaRequestEmployeeItem(
                item.EmployeeId.Trim(),
                item.LeaveTypeId,
                item.RequestedHours,
                item.RequestReason?.Trim() ?? string.Empty))
            .GroupBy(item => item.EmployeeId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList() ?? [];

        if (employeeRequests.Count == 0 ||
            employeeRequests.Count > 200 ||
            employeeRequests.Any(item => item.LeaveTypeId <= 0 || item.RequestedHours <= 0) ||
            request.QuotaYear is < 2000 or > 2200 ||
            string.IsNullOrWhiteSpace(request.RequestedBy))
        {
            return BadRequest("กรุณาเลือกพนักงานและกรอกข้อมูลคำขอให้ครบถ้วน");
        }

        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId) ||
            !await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();
        if (!string.Equals(actorEmployeeId, request.RequestedBy, StringComparison.OrdinalIgnoreCase))
            return Forbid();
        if (!await AreDirectReports(
                actorEmployeeId,
                employeeRequests.Select(item => item.EmployeeId).ToArray(),
                cancellationToken))
        {
            return BadRequest("เลือกขอวันลาเพิ่มได้เฉพาะพนักงานที่มี Boss หรือ Reporting To (Leave Approve) เป็นคุณ");
        }

        var attachmentError = ValidateAttachments(request.Attachment, request.Attachments, out var attachments);
        if (attachmentError is not null) return BadRequest(attachmentError);

        var actorName = await GetEmployeeName(actorEmployeeId, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var createdIds = new List<long>(employeeRequests.Count);
        string? documentNo = null;

        const string insertSql = """
            INSERT INTO public.leave_quota_requests
                (request_no, employee_id, leave_type_id, quota_year,
                 requested_hours, request_reason, requested_by,
                 requested_by_name)
            VALUES
                (@temporary_no, @employee_id, @leave_type_id, @quota_year,
                 @requested_hours, @reason, @requested_by,
                 @requested_by_name)
            RETURNING id
            """;
        const string historySql = """
            INSERT INTO public.leave_quota_request_history
                (leave_quota_request_id, action, details_text,
                 action_by, action_by_name)
            VALUES
                (@request_id, 'CREATE_REQUEST', @details,
                 @action_by, @action_by_name)
            """;

        try
        {
            foreach (var employeeRequest in employeeRequests.OrderBy(item => item.EmployeeId, StringComparer.Ordinal))
            {
                var reason = employeeRequest.RequestReason ?? string.Empty;
                long id;
                await using (var command = new NpgsqlCommand(insertSql, connection, transaction))
                {
                    command.Parameters.AddWithValue("temporary_no", $"TMP-{Guid.NewGuid():N}"[..30]);
                    command.Parameters.AddWithValue("employee_id", employeeRequest.EmployeeId);
                    command.Parameters.AddWithValue("leave_type_id", employeeRequest.LeaveTypeId);
                    command.Parameters.AddWithValue("quota_year", request.QuotaYear);
                    command.Parameters.AddWithValue("requested_hours", employeeRequest.RequestedHours);
                    command.Parameters.AddWithValue("reason", reason);
                    command.Parameters.AddWithValue("requested_by", actorEmployeeId);
                    command.Parameters.AddWithValue("requested_by_name", actorName);
                    id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
                }

                // Each quota row retains its own storage key for history and excess-quota accounting.
                var requestNo = documentNo is null ? $"LQR-{request.QuotaYear}-{id:000000}" : $"{documentNo}-{createdIds.Count:000}";
                await using (var command = new NpgsqlCommand(
                    "UPDATE public.leave_quota_requests SET request_no = @request_no, document_id = @document_id WHERE id = @id",
                    connection,
                    transaction))
                {
                    command.Parameters.AddWithValue("request_no", requestNo);
                    command.Parameters.Add(new NpgsqlParameter<long?>("document_id", createdIds.Count == 0 ? null : createdIds[0]));
                    command.Parameters.AddWithValue("id", id);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                documentNo ??= requestNo;

                await using (var command = new NpgsqlCommand(historySql, connection, transaction))
                {
                    command.Parameters.AddWithValue("request_id", id);
                    command.Parameters.AddWithValue(
                        "details",
                        BuildCreationDetails(employeeRequest.RequestedHours, reason));
                    command.Parameters.AddWithValue("action_by", actorEmployeeId);
                    command.Parameters.AddWithValue("action_by_name", actorName);
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                createdIds.Add(id);
            }
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict(
                "พนักงานอย่างน้อยหนึ่งคนมีคำขอประเภทนี้ที่รออนุมัติอยู่แล้ว " +
                "จึงยังไม่สร้างคำขอทั้งชุด");
        }

        foreach (var attachment in attachments)
            await SaveAttachment(createdIds[0], attachment, connection, transaction, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        await SendNotificationSafely(
            actorEmployeeId,
            "มีคำขอเพิ่มโควต้าวันลาแบบหลายรายการรอตรวจสอบ",
            $"เลขที่คำขอ {documentNo}\nผู้ขอ: {actorName}\nปีโควต้า: {request.QuotaYear}\nจำนวนพนักงาน: {createdIds.Count}");
        var created = new List<LeaveQuotaRequestDto>(createdIds.Count);
        foreach (var id in createdIds)
        {
            var item = await FindById(id, cancellationToken);
            if (item is not null)
                created.Add(item);
        }

        return StatusCode(StatusCodes.Status201Created, new[] { BuildDocument(created) });
    }

    private static string? ValidateAttachments(
        LeaveQuotaRequestAttachment? legacyAttachment, IReadOnlyList<LeaveQuotaRequestAttachment>? files,
        out List<StoredAttachment> attachments)
    {
        attachments = [];
        if ((files?.Count ?? 0) + (legacyAttachment is null ? 0 : 1) > LeaveQuotaRequestAttachment.MaxCount)
            return LeaveQuotaRequestAttachment.LimitsMessage;

        var uploads = files ?? [];
        if (legacyAttachment is not null)
            uploads = [legacyAttachment, .. uploads];
        if (uploads.Sum(file => (long)(file?.Content?.Length ?? 0)) > LeaveQuotaRequestAttachment.MaxTotalBytes)
            return LeaveQuotaRequestAttachment.LimitsMessage;

        foreach (var file in uploads)
        {
            var attachment = ValidateAttachment(file);
            if (attachment is null)
                return LeaveQuotaRequestAttachment.ValidationMessage;
            attachments.Add(attachment);
        }
        return null;
    }

    private static IReadOnlyList<LeaveQuotaAttachmentDto> ReadAttachments(NpgsqlDataReader reader, int index) =>
        reader.IsDBNull(index) ? [] : JsonSerializer.Deserialize<LeaveQuotaAttachmentDto[]>(reader.GetString(index)) ?? [];

    private static StoredAttachment? ValidateAttachment(LeaveQuotaRequestAttachment? attachment)
    {
        if (attachment?.Content is not { Length: > 0 and <= LeaveQuotaRequestAttachment.MaxBytes } content ||
            string.IsNullOrWhiteSpace(attachment.FileName))
            return null;

        var fileName = Path.GetFileName(attachment.FileName.Trim().Replace('\\', '/'));
        if (fileName.Length > 255 || fileName.Any(char.IsControl))
            return null;

        var contentType = LeaveQuotaRequestAttachment.GetContentType(fileName);
        if (contentType is null)
            return null;

        var bytes = content.AsSpan();
        var valid = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".xls" or ".doc" or ".ppt" => bytes.StartsWith(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }),
            ".xlsx" => IsZipAttachment(content, "xl/workbook.xml"),
            ".docx" => IsZipAttachment(content, "word/document.xml"),
            ".pptx" => IsZipAttachment(content, "ppt/presentation.xml"),
            ".zip" => IsZipAttachment(content),
            ".pdf" => bytes.StartsWith("%PDF-"u8),
            ".jpg" or ".jpeg" => bytes.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }),
            ".png" => bytes.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }),
            ".gif" => bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8),
            ".webp" => bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8),
            ".csv" or ".txt" => true,
            _ => false
        };

        return valid ? new StoredAttachment(fileName, contentType, content) : null;
    }

    private static bool IsZipAttachment(byte[] content, string? officeEntry = null)
    {
        try
        {
            using var stream = new MemoryStream(content, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            return officeEntry is null ? archive.Entries.Count > 0 :
                archive.GetEntry("[Content_Types].xml") is not null && archive.GetEntry(officeEntry) is not null;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    private static async Task SaveAttachment(long documentId, StoredAttachment attachment, NpgsqlConnection connection,
        NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.leave_quota_request_attachments
                (leave_quota_request_id, original_file_name, content_type, file_content)
            VALUES (@document_id, @name, @type, @content)
            """, connection, transaction);
        command.Parameters.AddWithValue("document_id", documentId);
        command.Parameters.AddWithValue("name", attachment.FileName);
        command.Parameters.AddWithValue("type", attachment.ContentType);
        command.Parameters.Add("content", NpgsqlDbType.Bytea).Value = attachment.Content;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record StoredAttachment(string FileName, string ContentType, byte[] Content);

    private async Task SendNotificationSafely(string senderEmployeeId, string title, string details)
    {
        try
        {
            await workflowNotificationService.SendAsync(
                "LEAVE_REQUEST_QUOTA", senderEmployeeId, title, details,
                "/leave/request-quota", CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Leave quota request was saved but email notification failed");
        }
    }

    [HttpPost("{id:long}/approve")]
    public Task<IActionResult> Approve(
        long id,
        ReviewLeaveQuotaRequest request,
        CancellationToken cancellationToken) =>
        Review(id, true, request, cancellationToken);

    [HttpPost("{id:long}/reject")]
    public Task<IActionResult> Reject(
        long id,
        ReviewLeaveQuotaRequest request,
        CancellationToken cancellationToken) =>
        Review(id, false, request, cancellationToken);

    private async Task<IActionResult> Review(
        long id,
        bool approve,
        ReviewLeaveQuotaRequest request,
        CancellationToken cancellationToken)
    {
        if (id <= 0 ||
            string.IsNullOrWhiteSpace(request.ReviewedBy) ||
            string.IsNullOrWhiteSpace(request.ReviewedByName))
            return BadRequest("ข้อมูลผู้ดำเนินการไม่ครบถ้วน");

        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId))
            return Unauthorized();
        if (!await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();
        if (!string.Equals(actorEmployeeId, request.ReviewedBy.Trim(), StringComparison.OrdinalIgnoreCase))
            return StatusCode(StatusCodes.Status403Forbidden, "บัญชีผู้ใช้งานไม่ตรงกับผู้ดำเนินการ");
        var actionKey = approve ? "APPROVE" : "REJECT";
        if (!await actionPermissionService.HasPermission(
                actorEmployeeId, "LEAVE_REQUEST_QUOTA", actionKey, cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ดำเนินการคำขอเพิ่มโควต้า");

        var actorName = await GetEmployeeName(actorEmployeeId, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        const string selectSql = """
            SELECT request.id, request.employee_id, request.leave_type_id, request.quota_year,
                   request.requested_hours, request.status, leave_type.default_hours,
                   request.requested_by, leave_type.code, request.request_no, leave_type.name_th
            FROM public.leave_quota_requests request
            JOIN public.leave_types leave_type ON leave_type.id = request.leave_type_id
            WHERE (request.id = @id AND request.document_id IS NULL) OR request.document_id = @id
            ORDER BY request.id
            FOR UPDATE OF request
            """;
        var items = new List<QuotaReviewItem>();
        await using (var command = new NpgsqlCommand(selectSql, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                items.Add(new QuotaReviewItem(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
                    reader.GetInt16(3), reader.GetDecimal(4), reader.GetString(5), reader.GetDecimal(6),
                    reader.GetString(7), reader.GetString(8), reader.GetString(9), reader.GetString(10)));
        }

        if (items.Count == 0)
            return NotFound("ไม่พบคำขอเพิ่มโควต้า");
        var document = items[0];
        if (items.Any(item => string.Equals(actorEmployeeId, item.RequestedBy, StringComparison.OrdinalIgnoreCase)))
            return StatusCode(
                StatusCodes.Status403Forbidden,
                "ไม่สามารถอนุมัติหรือไม่อนุมัติคำขอเพิ่มวันลาที่ตนเองเป็นผู้ยื่นได้");

        if (items.Any(item => item.Status != "PENDING"))
            return Conflict("ดำเนินการได้เฉพาะคำขอที่อยู่ในสถานะรออนุมัติ");

        if (!approve && string.IsNullOrWhiteSpace(request.Remark))
            return BadRequest("กรุณาระบุเหตุผลที่ไม่อนุมัติ");

        var approvalHours = new Dictionary<long, decimal>();
        if (approve)
        {
            if (request.Items is { } approvals)
            {
                foreach (var approval in approvals)
                    if (!approvalHours.TryAdd(approval.RequestId, approval.ApprovedHours))
                        return BadRequest("รายการอนุมัติของพนักงานซ้ำกัน");
            }
            else if (items.Count == 1 && request.ApprovedHours is decimal hours)
            {
                approvalHours.Add(document.Id, hours);
            }

            if (approvalHours.Count != items.Count ||
                items.Any(item => !approvalHours.TryGetValue(item.Id, out var hours) || hours <= 0))
                return BadRequest("กรุณาระบุจำนวนที่อนุมัติของพนักงานทุกคนให้มากกว่า 0");
        }

        var approvalYear = (short)GetBangkokToday().Year;
        if (approve && items.Any(item => item.QuotaYear != approvalYear || item.IsVacation))
        {
            await using var command = new NpgsqlCommand(
                "SELECT pg_advisory_xact_lock(hashtextextended(@lock_key, 0))", connection, transaction);
            command.Parameters.AddWithValue("lock_key", $"LEAVE_QUOTA_ANNUAL:{approvalYear}");
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var item in items.OrderBy(item => item.EmployeeId, StringComparer.Ordinal).ThenBy(item => item.LeaveTypeId))
        {
            decimal? approvedHours = approve ? approvalHours[item.Id] : null;
            if (!await ApplyReviewItem(connection, transaction, item, approvedHours, approvalYear,
                    actorEmployeeId, actorName, request.Remark, cancellationToken))
                return Conflict("คำขอนี้ถูกดำเนินการไปแล้ว");
        }

        await transaction.CommitAsync(cancellationToken);
        var emailDetails = items.Count == 1
            ? $"เลขที่คำขอ {document.RequestNo}\nประเภทการลา {document.LeaveTypeName}\nจำนวนที่ขอ {document.RequestedHours:0.##} ชั่วโมง"
            : $"เลขที่คำขอ {document.RequestNo}\nจำนวนพนักงาน {items.Count} คน\nจำนวนที่ขอรวม {items.Sum(item => item.RequestedHours):0.##} ชั่วโมง";
        if (approve)
            emailDetails += $"\nจำนวนที่อนุมัติ {approvalHours.Values.Sum():0.##} ชั่วโมง";
        await workflowNotificationService.SendReviewResultSafely(
            actorEmployeeId, document.RequestedBy,
            approve ? "อนุมัติคำขอเพิ่มวันลาแล้ว" : "ไม่อนุมัติคำขอเพิ่มวันลา",
            emailDetails, "/leave/request-quota", request.Remark);
        return NoContent();
    }

    private sealed record QuotaReviewItem(long Id, string EmployeeId, long LeaveTypeId, short QuotaYear,
        decimal RequestedHours, string Status, decimal DefaultHours, string RequestedBy, string LeaveTypeCode,
        string RequestNo, string LeaveTypeName)
    {
        public bool IsVacation => string.Equals(LeaveTypeCode, "VACATION", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<bool> ApplyReviewItem(NpgsqlConnection connection, NpgsqlTransaction transaction,
        QuotaReviewItem item, decimal? approvedHours, short approvalYear, string actorEmployeeId,
        string actorName, string? remark, CancellationToken cancellationToken)
    {
        var id = item.Id;
        var employeeId = item.EmployeeId;
        var leaveTypeId = item.LeaveTypeId;
        var quotaYear = item.QuotaYear;
        var approve = approvedHours.HasValue;

        const string updateRequestSql = """
            UPDATE public.leave_quota_requests
            SET status = @status,
                approved_hours = @approved_hours,
                reviewed_by = @reviewed_by,
                reviewed_by_name = @reviewed_by_name,
                reviewed_at = CURRENT_TIMESTAMP,
                review_remark = @remark
            WHERE id = @id AND status = 'PENDING'
            """;
        await using (var command = new NpgsqlCommand(updateRequestSql, connection, transaction))
        {
            command.Parameters.AddWithValue("status", approve ? "APPROVED" : "REJECTED");
            command.Parameters.Add(new NpgsqlParameter<decimal?>("approved_hours", approvedHours));
            command.Parameters.AddWithValue("reviewed_by", actorEmployeeId);
            command.Parameters.AddWithValue("reviewed_by_name", actorName);
            command.Parameters.Add(new NpgsqlParameter<string?>("remark", remark?.Trim()));
            command.Parameters.AddWithValue("id", id);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                return false;
        }

        if (approvedHours is decimal hours)
        {
            var isCrossYearApproval = quotaYear != approvalYear;
            var targetQuotaYear = isCrossYearApproval ? approvalYear : quotaYear;
            var creditedHours = hours;
            var excessHours = 0m;

            var isVacation = item.IsVacation;
            if (isCrossYearApproval || isVacation)
            {
                const string quotaLockSql = "SELECT pg_advisory_xact_lock(hashtextextended(@lock_key, 0))";
                await using (var quotaLockCommand = new NpgsqlCommand(quotaLockSql, connection, transaction))
                {
                    quotaLockCommand.Parameters.AddWithValue(
                        "lock_key", $"LEAVE_QUOTA:{employeeId}:{leaveTypeId}:{targetQuotaYear}");
                    await quotaLockCommand.ExecuteNonQueryAsync(cancellationToken);
                }
            }

            if (isCrossYearApproval && !isVacation)
            {
                const string currentQuotaSql = """
                    SELECT quota_hours
                    FROM public.leave_quotas
                    WHERE employee_id = @employee_id
                      AND leave_type_id = @leave_type_id
                      AND quota_year = @quota_year
                    FOR UPDATE
                    """;
                await using var currentQuotaCommand = new NpgsqlCommand(currentQuotaSql, connection, transaction);
                currentQuotaCommand.Parameters.AddWithValue("employee_id", employeeId);
                currentQuotaCommand.Parameters.AddWithValue("leave_type_id", leaveTypeId);
                currentQuotaCommand.Parameters.AddWithValue("quota_year", targetQuotaYear);
                var currentQuotaValue = await currentQuotaCommand.ExecuteScalarAsync(cancellationToken);
                var currentQuotaHours = currentQuotaValue is null or DBNull ? 0m : Convert.ToDecimal(currentQuotaValue);
                creditedHours = Math.Min(hours, Math.Max(item.DefaultHours - currentQuotaHours, 0m));
                excessHours = hours - creditedHours;
            }

            const string upsertQuotaSql = """
                INSERT INTO public.leave_quotas
                    (employee_id, leave_type_id, quota_year, quota_hours, notes,
                     created_by, created_by_name, updated_by, updated_by_name)
                VALUES
                    (@employee_id, @leave_type_id, @quota_year, @hours, @notes,
                     @action_by, @action_by_name, @action_by, @action_by_name)
                ON CONFLICT (employee_id, leave_type_id, quota_year)
                DO UPDATE SET
                    quota_hours = public.leave_quotas.quota_hours + EXCLUDED.quota_hours,
                    notes = EXCLUDED.notes,
                    updated_by = EXCLUDED.updated_by,
                    updated_by_name = EXCLUDED.updated_by_name
                RETURNING id, quota_hours
                """;
            long? quotaId = null;
            decimal totalQuotaHours = 0;
            if (creditedHours > 0)
            {
                await using var command = new NpgsqlCommand(upsertQuotaSql, connection, transaction);
                command.Parameters.AddWithValue("employee_id", employeeId);
                command.Parameters.AddWithValue("leave_type_id", leaveTypeId);
                command.Parameters.AddWithValue("quota_year", targetQuotaYear);
                command.Parameters.AddWithValue("hours", creditedHours);
                command.Parameters.AddWithValue("notes", $"เพิ่มจากคำขอ {id}");
                command.Parameters.AddWithValue("action_by", actorEmployeeId);
                command.Parameters.AddWithValue("action_by_name", actorName);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                await reader.ReadAsync(cancellationToken);
                quotaId = reader.GetInt64(0);
                totalQuotaHours = reader.GetDecimal(1);
            }

            if (quotaId.HasValue)
            {
                const string quotaHistorySql = """
                    INSERT INTO public.leave_quota_history
                        (leave_quota_id, action, details_text, after_data,
                         action_by, action_by_name)
                    VALUES
                        (@quota_id, 'UPDATE', @details, CAST(@after_data AS jsonb),
                         @action_by, @action_by_name)
                    """;
                await using var historyCommand = new NpgsqlCommand(quotaHistorySql, connection, transaction);
                historyCommand.Parameters.AddWithValue("quota_id", quotaId.Value);
                historyCommand.Parameters.AddWithValue(
                    "details",
                    $"อนุมัติคำขอเพิ่มโควต้า {hours:0.##} ชั่วโมง; " +
                    $"เพิ่มเข้าโควต้าปี {targetQuotaYear} จำนวน {creditedHours:0.##} ชั่วโมง; " +
                    $"โควต้ารวม {totalQuotaHours:0.##} ชั่วโมง" +
                    (excessHours > 0 ? $"; ส่วนเกิน {excessHours:0.##} ชั่วโมง" : string.Empty));
                historyCommand.Parameters.AddWithValue(
                    "after_data",
                    $"{{\"quotaHours\":{totalQuotaHours.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
                    $"\"creditedHours\":{creditedHours.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
                    $"\"excessHours\":{excessHours.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");
                historyCommand.Parameters.AddWithValue("action_by", actorEmployeeId);
                historyCommand.Parameters.AddWithValue("action_by_name", actorName);
                await historyCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            if (isCrossYearApproval)
            {
                const string excessSql = """
                    INSERT INTO public.leave_quota_excess_details
                        (employee_id, leave_type_id, quota_year, source_type, source_id,
                         source_year, requested_hours, credited_hours, excess_hours, notes)
                    VALUES
                        (@employee_id, @leave_type_id, @quota_year, 'LEAVE_QUOTA_REQUEST', @source_id,
                         @source_year, @requested_hours, @credited_hours, @excess_hours, @notes)
                    ON CONFLICT (source_type, source_id) DO NOTHING
                    """;
                await using var excessCommand = new NpgsqlCommand(excessSql, connection, transaction);
                excessCommand.Parameters.AddWithValue("employee_id", employeeId);
                excessCommand.Parameters.AddWithValue("leave_type_id", leaveTypeId);
                excessCommand.Parameters.AddWithValue("quota_year", targetQuotaYear);
                excessCommand.Parameters.AddWithValue("source_id", id);
                excessCommand.Parameters.AddWithValue("source_year", quotaYear);
                excessCommand.Parameters.AddWithValue("requested_hours", hours);
                excessCommand.Parameters.AddWithValue("credited_hours", creditedHours);
                excessCommand.Parameters.AddWithValue("excess_hours", excessHours);
                excessCommand.Parameters.AddWithValue(
                    "notes", $"คำขอปี {quotaYear} อนุมัติในปี {targetQuotaYear}");
                await excessCommand.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        const string requestHistorySql = """
            INSERT INTO public.leave_quota_request_history
                (leave_quota_request_id, action, details_text, action_by, action_by_name)
            VALUES
                (@request_id, @action, @details, @action_by, @action_by_name)
            """;
        await using (var command = new NpgsqlCommand(requestHistorySql, connection, transaction))
        {
            command.Parameters.AddWithValue("request_id", id);
            command.Parameters.AddWithValue("action", approve ? "APPROVE" : "REJECT");
            command.Parameters.AddWithValue(
                "details",
                approve
                    ? $"อนุมัติเพิ่มโควต้า {approvedHours!.Value:0.##} ชั่วโมง" +
                      (string.IsNullOrWhiteSpace(remark) ? string.Empty : $"; หมายเหตุ: {remark.Trim()}")
                    : $"ไม่อนุมัติคำขอ; เหตุผล: {remark!.Trim()}");
            command.Parameters.AddWithValue("action_by", actorEmployeeId);
            command.Parameters.AddWithValue("action_by_name", actorName);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        return true;
    }

    private async Task<string?> GetActorEmployeeId(CancellationToken cancellationToken)
    {
        var localEmployeeId = User.FindFirstValue("employee_id");
        if (!string.IsNullOrWhiteSpace(localEmployeeId))
            return localEmployeeId.Trim();

        var tenantId = User.FindFirstValue("tid");
        var objectId = User.FindFirstValue("oid");
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId))
            return null;

        const string sql = """
            SELECT employee_id
            FROM public.microsoft_accounts
            WHERE tenant_id = @tenant_id AND entra_object_id = @object_id
              AND is_active = TRUE
            LIMIT 1
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        command.Parameters.AddWithValue("object_id", objectId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private async Task<ActionResult?> ValidateCommentReadAccess(
        long requestId, CancellationToken cancellationToken)
    {
        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId)) return Forbid();

        if (!await LeaveQuotaRequestExists(requestId, cancellationToken)) return NotFound();
        return await pageAccessService.HasAccess(
            actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken)
            ? null
            : StatusCode(StatusCodes.Status403Forbidden,
                "ไม่มีสิทธิ์ดูความคิดเห็นของคำขอเพิ่มวันลานี้");
    }

    private async Task<ActionResult?> ValidateCommentWriteAccess(
        long requestId, CancellationToken cancellationToken)
    {
        var actorEmployeeId = await GetActorEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(actorEmployeeId) ||
            !await pageAccessService.HasAccess(actorEmployeeId, "LEAVE_REQUEST_QUOTA", cancellationToken))
            return Forbid();

        const string sql = "SELECT requested_by FROM public.leave_quota_requests WHERE id = @id AND document_id IS NULL";
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", requestId);
        var requestedBy = (string?)await command.ExecuteScalarAsync(cancellationToken);
        if (requestedBy is null) return NotFound();

        if (string.Equals(actorEmployeeId, requestedBy, StringComparison.OrdinalIgnoreCase))
            return null;

        foreach (var action in new[] { "APPROVE", "REJECT", "CHECK" })
            if (await actionPermissionService.HasPermission(
                    actorEmployeeId, "LEAVE_REQUEST_QUOTA", action, cancellationToken))
                return null;

        return StatusCode(StatusCodes.Status403Forbidden,
            "คุณมีสิทธิ์อ่านความคิดเห็น แต่ไม่มีสิทธิ์ตอบกลับคำขอนี้");
    }

    private async Task<bool> LeaveQuotaRequestExists(
        long requestId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(
            "SELECT EXISTS(SELECT 1 FROM public.leave_quota_requests WHERE id = @id AND document_id IS NULL)");
        command.Parameters.AddWithValue("id", requestId);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private static string BuildCreationDetails(decimal hours, string reason)
    {
        var details = $"ขอเพิ่มโควต้า {hours:0.##} ชั่วโมง ({hours / 8:0.##} วัน)";
        return reason.Length == 0 ? details : $"{details}; เหตุผล: {reason}";
    }

    private async Task<string> GetEmployeeName(
        string employeeId, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE(NULLIF(BTRIM(b.full_name_th), ''), NULLIF(BTRIM(b.full_name_en), ''), e.employee_code)
            FROM public.employees e
            LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
            WHERE UPPER(BTRIM(e.employee_code)) = UPPER(BTRIM(@employee_id))
            ORDER BY e.is_active DESC NULLS LAST, e.id
            LIMIT 1
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", employeeId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken)
            ?? User.FindFirstValue("name")
            ?? employeeId;
    }

    private static DateOnly GetBangkokToday() =>
        DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));

    private async Task<bool> AreDirectReports(
        string managerEmployeeId,
        IReadOnlyCollection<string> employeeIds,
        CancellationToken cancellationToken)
    {
        if (employeeIds.Count == 0)
            return false;

        const string sql = """
            WITH manager AS
            (
                SELECT e.id, e.employee_code,
                       ARRAY_REMOVE(ARRAY[
                           NULLIF(REGEXP_REPLACE(UPPER(BTRIM(COALESCE(b.full_name_th, ''))), '\s+', ' ', 'g'), ''),
                           NULLIF(REGEXP_REPLACE(UPPER(BTRIM(COALESCE(b.full_name_en, ''))), '\s+', ' ', 'g'), ''),
                           NULLIF(REGEXP_REPLACE(UPPER(BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th))), '\s+', ' ', 'g'), ''),
                           NULLIF(REGEXP_REPLACE(UPPER(BTRIM(CONCAT_WS(' ', b.first_name_en, b.last_name_en))), '\s+', ' ', 'g'), '')
                       ], NULL) AS names
                FROM public.employees e
                JOIN public.employee_basic_info b ON b.employee_id = e.id
                WHERE UPPER(BTRIM(e.employee_code)) = UPPER(BTRIM(@manager_employee_id))
                  AND e.is_active = TRUE
                LIMIT 1
            ), requested AS
            (
                SELECT DISTINCT BTRIM(value) AS employee_code
                FROM UNNEST(@employee_ids::text[]) AS value
                WHERE BTRIM(value) <> ''
            )
            SELECT COUNT(*) = 0
            FROM requested r
            WHERE NOT EXISTS
            (
                SELECT 1
                FROM public.employees e
                JOIN public.employee_company_info c ON c.employee_id = e.id
                CROSS JOIN manager m
                WHERE e.is_active = TRUE
                  AND UPPER(BTRIM(e.employee_code)) = UPPER(r.employee_code)
                  AND e.id <> m.id
                  AND
                  (
                      UPPER(BTRIM(COALESCE(c.supervisor_employee_id, ''))) = UPPER(m.employee_code)
                      OR UPPER(BTRIM(COALESCE(c.leave_approver_employee_id, ''))) = UPPER(m.employee_code)
                      OR REGEXP_REPLACE(UPPER(BTRIM(COALESCE(c.supervisor_name, ''))), '\s+', ' ', 'g') = ANY(m.names)
                      OR REGEXP_REPLACE(UPPER(BTRIM(COALESCE(c.leave_approver_name, ''))), '\s+', ' ', 'g') = ANY(m.names)
                  )
            )
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("manager_employee_id", managerEmployeeId);
        command.Parameters.AddWithValue("employee_ids", employeeIds.ToArray());
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private async Task<LeaveQuotaRequestDto?> FindById(long id, CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT r.id, r.request_no, r.employee_id, r.leave_type_id,
                   t.name_th, r.quota_year, r.requested_hours,
                   r.approved_hours, r.request_reason, r.status, r.requested_by_name,
                   r.requested_at, r.requested_by,
                   (SELECT COUNT(*)::int FROM public.leave_quota_request_comments comment
                    WHERE comment.leave_quota_request_id=r.id AND comment.is_active=TRUE),
                   {AttachmentListSql}
            FROM public.leave_quota_requests r
            JOIN public.leave_types t ON t.id = r.leave_type_id
            WHERE r.id = @id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new LeaveQuotaRequestDto(
            reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetInt64(3), reader.GetString(4), reader.GetInt16(5),
            reader.GetDecimal(6), reader.IsDBNull(7) ? null : reader.GetDecimal(7),
            reader.GetString(8), reader.GetString(9),
            reader.GetString(10), reader.GetFieldValue<DateTimeOffset>(11))
            {
                RequestedBy = reader.GetString(12),
                CommentCount = reader.GetInt32(13),
                Attachments = ReadAttachments(reader, 14)
            };
    }

    private async Task<IReadOnlyList<LeaveCommentAttachmentDto>> LoadCommentAttachments(long commentId,CancellationToken cancellationToken)
    {
        var result=new List<LeaveCommentAttachmentDto>();
        await using var command=dataSource.CreateCommand("""
            SELECT id,original_file_name,content_type,file_size_bytes,uploaded_at
            FROM public.leave_quota_request_comment_attachments
            WHERE leave_quota_request_comment_id=@comment_id ORDER BY uploaded_at,id
            """);
        command.Parameters.AddWithValue("comment_id",commentId);
        await using var reader=await command.ExecuteReaderAsync(cancellationToken);
        while(await reader.ReadAsync(cancellationToken))
            result.Add(new LeaveCommentAttachmentDto(reader.GetInt64(0),reader.GetString(1),reader.GetString(2),reader.GetInt64(3),reader.GetFieldValue<DateTimeOffset>(4)));
        return result;
    }

    private static string? ValidateCommentAttachments(IReadOnlyList<LeaveCommentAttachmentUploadDto>? attachments)
    {
        if((attachments?.Count??0)>5)return "แนบรูปได้ไม่เกิน 5 รูปต่อ Comment";
        foreach(var attachment in attachments??[])
            if(string.IsNullOrWhiteSpace(attachment.FileName)||attachment.ContentType.ToLowerInvariant() is not ("image/png" or "image/jpeg" or "image/webp")||attachment.Content is null||attachment.Content.Length is < 1 or > 3145728)
                return "รองรับเฉพาะ PNG, JPG และ WEBP ขนาดไม่เกิน 3 MB";
        return null;
    }
}
