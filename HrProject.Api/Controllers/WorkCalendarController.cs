using HrProject.Shared.Models;
using HrProject.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using System.Security.Claims;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/work-calendar")]
public sealed class WorkCalendarController(
    NpgsqlDataSource dataSource,
    PageAccessService pageAccessService,
    PageActionPermissionService actionPermissionService) : ControllerBase
{
    private static readonly string[] ValidDayTypes = ["PUBLIC_HOLIDAY", "WORKING_SATURDAY"];

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<WorkCalendarDayDto>>> GetAll(
        [FromQuery] int? year,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, calendar_date, day_type, name, note,
                   updated_by, updated_by_name, updated_at, name_en
            FROM public.work_calendar_days
            WHERE (@year IS NULL OR EXTRACT(YEAR FROM calendar_date) = @year)
            ORDER BY calendar_date, id
            """;

        var result = new List<WorkCalendarDayDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<int?>("year", year));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(ReadCalendarDay(reader));

        return Ok(result);
    }

    [HttpPost]
    public async Task<ActionResult<WorkCalendarDayDto>> Save(
        SaveWorkCalendarDayRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await GetAuthorizedEditor(cancellationToken);
        if (actor is null || !string.Equals(actor, request.ActionBy, StringComparison.OrdinalIgnoreCase)) return Forbid();
        var dayType = request.DayType.Trim().ToUpperInvariant();
        var validationError = Validate(
            dayType,
            request.Name,
            request.NameEnglish,
            request.ActionBy,
            request.ActionByName);
        if (validationError is not null)
            return BadRequest(validationError);

        const string sql = """
            INSERT INTO public.work_calendar_days
                (calendar_date, day_type, name, name_en, note,
                 created_by, created_by_name, updated_by, updated_by_name)
            VALUES
                (@calendar_date, @day_type, @name, @name_en, @note,
                 @action_by, @action_by_name, @action_by, @action_by_name)
            ON CONFLICT (calendar_date)
            DO UPDATE SET
                day_type = EXCLUDED.day_type,
                name = EXCLUDED.name,
                name_en = COALESCE(EXCLUDED.name_en, work_calendar_days.name_en),
                note = EXCLUDED.note,
                updated_by = EXCLUDED.updated_by,
                updated_by_name = EXCLUDED.updated_by_name,
                updated_at = CURRENT_TIMESTAMP
            RETURNING id
            """;

        long id;
        await using (var command = dataSource.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("calendar_date", request.CalendarDate);
            command.Parameters.AddWithValue("day_type", dayType);
            command.Parameters.AddWithValue("name", request.Name.Trim());
            command.Parameters.Add(new NpgsqlParameter<string?>("name_en", request.NameEnglish?.Trim()));
            command.Parameters.Add(new NpgsqlParameter<string?>(
                "note",
                string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim()));
            command.Parameters.AddWithValue("action_by", request.ActionBy.Trim());
            command.Parameters.AddWithValue("action_by_name", request.ActionByName.Trim());
            id = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        var saved = await FindById(id, cancellationToken);
        return Ok(saved);
    }

    [HttpPut("{id:long}")]
    public async Task<ActionResult<WorkCalendarDayDto>> Update(
        long id,
        SaveWorkCalendarDayRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await GetAuthorizedEditor(cancellationToken);
        if (actor is null || !string.Equals(actor, request.ActionBy, StringComparison.OrdinalIgnoreCase)) return Forbid();
        var dayType = request.DayType.Trim().ToUpperInvariant();
        var validationError = Validate(
            dayType,
            request.Name,
            request.NameEnglish,
            request.ActionBy,
            request.ActionByName);
        if (validationError is not null)
            return BadRequest(validationError);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var duplicateCommand = new NpgsqlCommand("""
            SELECT EXISTS
            (
                SELECT 1 FROM public.work_calendar_days
                WHERE calendar_date = @calendar_date AND id <> @id
            )
            """, connection, transaction))
        {
            duplicateCommand.Parameters.AddWithValue("calendar_date", request.CalendarDate);
            duplicateCommand.Parameters.AddWithValue("id", id);
            if ((bool)(await duplicateCommand.ExecuteScalarAsync(cancellationToken))!)
                return Conflict($"วันที่ {request.CalendarDate:dd/MM/yyyy} มีรายการปฏิทินอยู่แล้ว");
        }

        const string sql = """
            UPDATE public.work_calendar_days
            SET calendar_date = @calendar_date,
                day_type = @day_type,
                name = @name,
                name_en = COALESCE(@name_en, name_en),
                note = @note,
                updated_by = @action_by,
                updated_by_name = @action_by_name,
                updated_at = CURRENT_TIMESTAMP
            WHERE id = @id
            RETURNING id
            """;
        try
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("calendar_date", request.CalendarDate);
            command.Parameters.AddWithValue("day_type", dayType);
            command.Parameters.AddWithValue("name", request.Name.Trim());
            command.Parameters.Add(new NpgsqlParameter<string?>("name_en", request.NameEnglish?.Trim()));
            command.Parameters.Add(new NpgsqlParameter<string?>(
                "note", string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim()));
            command.Parameters.AddWithValue("action_by", request.ActionBy.Trim());
            command.Parameters.AddWithValue("action_by_name", request.ActionByName.Trim());
            command.Parameters.AddWithValue("id", id);
            if (await command.ExecuteScalarAsync(cancellationToken) is null)
                return NotFound();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict($"วันที่ {request.CalendarDate:dd/MM/yyyy} มีรายการปฏิทินอยู่แล้ว");
        }

        await transaction.CommitAsync(cancellationToken);
        var saved = await FindById(id, cancellationToken);
        return Ok(saved);
    }

    [HttpPost("batch")]
    public async Task<ActionResult> SaveBatch(
        SaveWorkCalendarDaysBatchRequest request,
        CancellationToken cancellationToken)
    {
        var actor = await GetAuthorizedEditor(cancellationToken);
        if (actor is null || !string.Equals(actor, request.ActionBy, StringComparison.OrdinalIgnoreCase)) return Forbid();
        if (request.Items.Count == 0)
            return BadRequest("กรุณาเลือกอย่างน้อย 1 วัน");
        if (request.Items.Count > 366)
            return BadRequest("บันทึกได้ครั้งละไม่เกิน 366 วัน");
        if (request.Items.Select(item => item.CalendarDate).Distinct().Count() != request.Items.Count)
            return BadRequest("พบวันที่ซ้ำในรายการที่เลือก");

        var items = request.Items
            .Select(item => (Item: item, DayType: (item.DayType ?? request.DayType).Trim().ToUpperInvariant()))
            .ToArray();

        foreach (var (item, dayType) in items)
        {
            var validationError = Validate(
                dayType,
                item.Name,
                item.NameEnglish,
                request.ActionBy,
                request.ActionByName);
            if (validationError is not null)
                return BadRequest($"{item.CalendarDate:dd/MM/yyyy}: {validationError}");
        }

        const string sql = """
            INSERT INTO public.work_calendar_days
                (calendar_date, day_type, name, name_en, note,
                 created_by, created_by_name, updated_by, updated_by_name)
            VALUES
                (@calendar_date, @day_type, @name, @name_en, @note,
                 @action_by, @action_by_name, @action_by, @action_by_name)
            ON CONFLICT (calendar_date)
            DO UPDATE SET
                day_type = EXCLUDED.day_type,
                name = EXCLUDED.name,
                name_en = COALESCE(EXCLUDED.name_en, work_calendar_days.name_en),
                note = EXCLUDED.note,
                updated_by = EXCLUDED.updated_by,
                updated_by_name = EXCLUDED.updated_by_name,
                updated_at = CURRENT_TIMESTAMP
            """;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        foreach (var (item, dayType) in items)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("calendar_date", item.CalendarDate);
            command.Parameters.AddWithValue("day_type", dayType);
            command.Parameters.AddWithValue("name", item.Name.Trim());
            command.Parameters.Add(new NpgsqlParameter<string?>("name_en", item.NameEnglish?.Trim()));
            command.Parameters.Add(new NpgsqlParameter<string?>(
                "note",
                string.IsNullOrWhiteSpace(item.Note) ? null : item.Note.Trim()));
            command.Parameters.AddWithValue("action_by", request.ActionBy.Trim());
            command.Parameters.AddWithValue("action_by_name", request.ActionByName.Trim());
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return Ok(new { count = request.Items.Count });
    }

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id, CancellationToken cancellationToken)
    {
        if (await GetAuthorizedEditor(cancellationToken) is null) return Forbid();
        const string sql = "DELETE FROM public.work_calendar_days WHERE id = @id";
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        var affectedRows = await command.ExecuteNonQueryAsync(cancellationToken);
        return affectedRows == 0 ? NotFound() : NoContent();
    }

    private async Task<WorkCalendarDayDto?> FindById(long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, calendar_date, day_type, name, note,
                   updated_by, updated_by_name, updated_at, name_en
            FROM public.work_calendar_days
            WHERE id = @id
            """;

        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadCalendarDay(reader) : null;
    }

    private static string? Validate(
        string dayType,
        string name,
        string? nameEnglish,
        string actionBy,
        string actionByName)
    {
        if (!ValidDayTypes.Contains(dayType, StringComparer.Ordinal))
            return "ประเภทวันในปฏิทินไม่ถูกต้อง";
        if (string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(actionBy) ||
            string.IsNullOrWhiteSpace(actionByName))
            return "กรุณากรอกชื่อวันและข้อมูลผู้บันทึกให้ครบถ้วน";
        if (name.Trim().Length > 200 || nameEnglish?.Trim().Length > 200)
            return "ชื่อแต่ละภาษาต้องไม่เกิน 200 ตัวอักษร";
        return null;
    }

    private static WorkCalendarDayDto ReadCalendarDay(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetFieldValue<DateOnly>(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.GetString(5),
        reader.GetString(6),
        reader.GetFieldValue<DateTimeOffset>(7),
        reader.IsDBNull(8) ? null : reader.GetString(8));

    private async Task<string?> GetAuthorizedEditor(CancellationToken cancellationToken)
    {
        var employeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(employeeId) ||
            !await pageAccessService.HasAccess(employeeId, "WORK_CALENDAR", cancellationToken) ||
            !await actionPermissionService.HasPermission(employeeId, "WORK_CALENDAR", "MANAGE", cancellationToken))
            return null;
        return employeeId;
    }

    private async Task<string?> ResolveAuthenticatedEmployeeId(CancellationToken cancellationToken)
    {
        var employeeId = User.FindFirstValue("employee_id");
        if (!string.IsNullOrWhiteSpace(employeeId)) return employeeId;

        var tenantId = User.FindFirstValue("tid");
        var objectId = User.FindFirstValue("oid");
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId)) return null;

        const string sql = """
            SELECT employee_id
            FROM public.microsoft_accounts
            WHERE tenant_id = @tenant_id AND entra_object_id = @object_id AND is_active = TRUE
            LIMIT 1
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        command.Parameters.AddWithValue("object_id", objectId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}
