using HrProject.Shared.Models;
using HrProject.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using System.Security.Claims;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/system-master-data")]
public sealed class SystemMasterDataController(
    NpgsqlDataSource dataSource,
    PageAccessService pageAccessService,
    PageActionPermissionService actionPermissionService) : ControllerBase
{
    private static readonly MasterDataCategoryDto[] Categories =
    [
        new("BUSINESS_UNIT", "Business Unit", 10),
        new("DEPARTMENT", "แผนก", 20),
        new("PRODUCT_BUSINESS_UNIT", "Product BU", 25),
        new("BRAND", "Brand", 26),
        new("COMM_GROUP", "Comm.Group", 27),
        new("LEAVE_TYPE", "ประเภทการลา", 30, true),
        new("LEAVE_KIND", "ชนิดการลา", 40),
        new("POSITION", "ตำแหน่ง", 50),
        new("COMPANY", "บริษัท", 60),
        new("EMPLOYMENT_TYPE", "ประเภทพนักงาน", 70),
        new("WORK_SCHEDULE", "เวลาทำงาน", 80),
        new("WORK_LOCATION", "สถานที่ทำงาน", 90),
        new("BRANCH", "Branch", 91),
        new("CHECKLIST_TYPE", "ประเภท Checklist", 92),
        new("REPORTING_TO_TYPE", "ประเภท Reporting To", 95),
        new("TITLE", "คำนำหน้าชื่อ", 100),
        new("RELIGION", "ศาสนา", 110),
        new("BLOOD_TYPE", "กรุ๊ปเลือด", 120),
        new("MARITAL_STATUS", "สถานภาพสมรส", 130),
        new("PROVINCE", "จังหวัด", 140),
        new("DISTRICT", "อำเภอ / เขต", 150),
        new("SUBDISTRICT", "ตำบล / แขวง", 160),
        new("POSTAL_CODE", "รหัสไปรษณีย์", 170),
        new("ATTENDANCE_EVENT_TYPE", "ประเภท Event การมาทำงาน", 180, false, true)
    ];

    [HttpGet("categories")]
    public ActionResult<IReadOnlyList<MasterDataCategoryDto>> GetCategories() => Ok(Categories);

    [HttpGet("items")]
    public async Task<ActionResult<IReadOnlyList<MasterDataItemDto>>> GetItems(
        [FromQuery] string category,
        [FromQuery] bool includeInactive = true,
        [FromQuery] long? parentItemId = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsGenericCategory(category))
            return BadRequest("ไม่พบหมวดข้อมูลพื้นฐานที่ระบุ");

        var sql = """
            SELECT item.id, item.category_code, item.item_code, item.name_th, item.name_en,
                   item.display_order, item.is_active, item.parent_item_id,
                   parent.name_th, item.updated_at,
                   grandparent.id, grandparent.name_th
            FROM public.system_master_items item
            LEFT JOIN public.system_master_items parent ON parent.id = item.parent_item_id
            LEFT JOIN public.system_master_items grandparent ON grandparent.id = parent.parent_item_id
            WHERE item.category_code = @category
              AND (@include_inactive OR item.is_active = TRUE)
            """;
        if (parentItemId.HasValue)
            sql += " AND item.parent_item_id = @parent_item_id";
        sql += " ORDER BY item.display_order, parent.name_th, item.name_th, item.id";
        var result = new List<MasterDataItemDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("category", category.Trim().ToUpperInvariant());
        command.Parameters.AddWithValue("include_inactive", includeInactive);
        if (parentItemId.HasValue)
            command.Parameters.AddWithValue("parent_item_id", parentItemId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new MasterDataItemDto(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetFieldValue<DateTimeOffset>(9))
            {
                GrandparentItemId = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                GrandparentItemName = reader.IsDBNull(11) ? null : reader.GetString(11)
            });
        }
        return Ok(result);
    }

    [HttpGet("items/all")]
    public async Task<ActionResult<IReadOnlyList<MasterDataItemDto>>> GetAllItems(
        [FromQuery] bool includeInactive = false,
        [FromQuery] string? categories = null,
        CancellationToken cancellationToken = default)
    {
        var requestedCategories = (categories ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(value => value.ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (requestedCategories.Any(category => !IsGenericCategory(category)))
            return BadRequest("พบหมวดข้อมูลพื้นฐานที่ไม่ถูกต้อง");

        var sql = """
            SELECT item.id, item.category_code, item.item_code, item.name_th, item.name_en,
                   item.display_order, item.is_active, item.parent_item_id,
                   parent.name_th, item.updated_at,
                   grandparent.id, grandparent.name_th
            FROM public.system_master_items item
            LEFT JOIN public.system_master_items parent ON parent.id = item.parent_item_id
            LEFT JOIN public.system_master_items grandparent ON grandparent.id = parent.parent_item_id
            WHERE (@include_inactive OR item.is_active = TRUE)
            """;
        if (requestedCategories.Length > 0)
            sql += " AND item.category_code = ANY(@categories)";
        sql += " ORDER BY item.category_code, item.display_order, parent.name_th, item.name_th, item.id";
        var result = new List<MasterDataItemDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("include_inactive", includeInactive);
        if (requestedCategories.Length > 0)
            command.Parameters.AddWithValue("categories", requestedCategories);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new MasterDataItemDto(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt32(5), reader.GetBoolean(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetFieldValue<DateTimeOffset>(9))
            {
                GrandparentItemId = reader.IsDBNull(10) ? null : reader.GetInt64(10),
                GrandparentItemName = reader.IsDBNull(11) ? null : reader.GetString(11)
            });
        }
        return Ok(result);
    }

    [HttpPost("items")]
    public Task<ActionResult<MasterDataItemDto>> CreateItem(
        SaveMasterDataItemRequest request,
        CancellationToken cancellationToken) => SaveItem(null, request, cancellationToken);

    [HttpPut("items/{id:long}")]
    public Task<ActionResult<MasterDataItemDto>> UpdateItem(
        long id,
        SaveMasterDataItemRequest request,
        CancellationToken cancellationToken) => SaveItem(id, request, cancellationToken);

    [HttpGet("product-items")]
    public async Task<ActionResult<IReadOnlyList<MasterDataItemDto>>> GetProductItems(
        [FromQuery] string category, [FromQuery] bool includeInactive = true,
        CancellationToken cancellationToken = default)
    {
        var config = ProductMasterColumns(category);
        if (config is null) return BadRequest("ไม่พบหมวดข้อมูล Product ที่ระบุ");
        var (table, codeColumn, nameColumn) = config.Value;
        var result = new List<MasterDataItemDto>();
        await using var command = dataSource.CreateCommand($"""
            SELECT id,{codeColumn},{nameColumn},display_order,is_active,updated_at
            FROM public.{table}
            WHERE (@include_inactive OR is_active=TRUE)
            ORDER BY display_order,{nameColumn},id
            """);
        command.Parameters.AddWithValue("include_inactive", includeInactive);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new MasterDataItemDto(reader.GetInt64(0), category.ToUpperInvariant(),
                reader.GetString(1), reader.GetString(2), null, reader.GetInt32(3),
                reader.GetBoolean(4), null, null, reader.GetFieldValue<DateTimeOffset>(5)));
        return Ok(result);
    }

    [HttpPost("product-items")]
    public Task<ActionResult<MasterDataItemDto>> CreateProductItem(
        SaveMasterDataItemRequest request, CancellationToken cancellationToken) =>
        SaveProductItem(null, request, cancellationToken);

    [HttpPut("product-items/{id:long}")]
    public Task<ActionResult<MasterDataItemDto>> UpdateProductItem(
        long id, SaveMasterDataItemRequest request, CancellationToken cancellationToken) =>
        SaveProductItem(id, request, cancellationToken);

    private async Task<ActionResult<MasterDataItemDto>> SaveProductItem(
        long? id, SaveMasterDataItemRequest request, CancellationToken cancellationToken)
    {
        if (!await CanSave(id, request.IsActive, cancellationToken)) return Forbid();
        var config = ProductMasterColumns(request.CategoryCode);
        var code = request.ItemCode?.Trim() ?? string.Empty;
        var name = request.NameTh?.Trim() ?? string.Empty;
        if (config is null || code.Length is < 1 or > 50 || name.Length is < 1 or > 200 ||
            request.DisplayOrder < 0)
            return BadRequest("กรุณากรอกรหัส ชื่อ และลำดับให้ถูกต้อง");
        var (table, codeColumn, nameColumn) = config.Value;
        var sql = id.HasValue
            ? $"""
              UPDATE public.{table} SET {codeColumn}=@code,{nameColumn}=@name,
                  display_order=@display_order,is_active=@is_active
              WHERE id=@id RETURNING id
              """
            : $"""
              INSERT INTO public.{table}({codeColumn},{nameColumn},display_order,is_active)
              VALUES(@code,@name,@display_order,@is_active) RETURNING id
              """;
        try
        {
            await using var command = dataSource.CreateCommand(sql);
            if (id.HasValue) command.Parameters.AddWithValue("id", id.Value);
            command.Parameters.AddWithValue("code", code);
            command.Parameters.AddWithValue("name", name);
            command.Parameters.AddWithValue("display_order", request.DisplayOrder);
            command.Parameters.AddWithValue("is_active", request.IsActive);
            var savedId = (long?)await command.ExecuteScalarAsync(cancellationToken);
            if (!savedId.HasValue) return NotFound();
            return Ok(new MasterDataItemDto(savedId.Value, request.CategoryCode.ToUpperInvariant(),
                code, name, null, request.DisplayOrder, request.IsActive, null, null,
                DateTimeOffset.UtcNow));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("รหัสหรือชื่อนี้มีอยู่แล้วใน Master");
        }
    }

    private static (string Table, string Code, string Name)? ProductMasterColumns(string? category) =>
        category?.Trim().ToUpperInvariant() switch
        {
            "PRODUCT_BUSINESS_UNIT" => ("product_business_units", "product_business_unit_code", "product_business_unit_name"),
            "BRAND" => ("brands", "brand_code", "brand_name"),
            "COMM_GROUP" => ("comm_groups", "comm_group_code", "comm_group_name"),
            _ => null
        };

    [HttpGet("leave-types")]
    public async Task<ActionResult<IReadOnlyList<LeaveTypeMasterDto>>> GetLeaveTypes(
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, code, name_th, default_hours,
                   default_bonus_deduction_enabled, default_bonus_deduction_percent,
                   is_active, updated_at
            FROM public.leave_types
            ORDER BY id
            """;
        var result = new List<LeaveTypeMasterDto>();
        await using var command = dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new LeaveTypeMasterDto(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetDecimal(3), reader.GetBoolean(4), reader.GetDecimal(5),
                reader.GetBoolean(6), reader.GetFieldValue<DateTimeOffset>(7)));
        }
        return Ok(result);
    }

    [HttpPost("leave-types")]
    public Task<ActionResult<LeaveTypeMasterDto>> CreateLeaveType(
        SaveLeaveTypeMasterRequest request,
        CancellationToken cancellationToken) => SaveLeaveType(null, request, cancellationToken);

    [HttpPut("leave-types/{id:long}")]
    public Task<ActionResult<LeaveTypeMasterDto>> UpdateLeaveType(
        long id,
        SaveLeaveTypeMasterRequest request,
        CancellationToken cancellationToken) => SaveLeaveType(id, request, cancellationToken);

    [HttpGet("work-schedules")]
    public async Task<ActionResult<IReadOnlyList<WorkScheduleMasterDto>>> GetWorkSchedules(
        [FromQuery] bool includeInactive = true,
        CancellationToken cancellationToken = default) =>
        Ok(await LoadWorkSchedules(null, includeInactive, cancellationToken));

    [HttpPost("work-schedules")]
    public Task<ActionResult<WorkScheduleMasterDto>> CreateWorkSchedule(
        SaveWorkScheduleMasterRequest request,
        CancellationToken cancellationToken) => SaveWorkSchedule(null, request, cancellationToken);

    [HttpPut("work-schedules/{id:long}")]
    public Task<ActionResult<WorkScheduleMasterDto>> UpdateWorkSchedule(
        long id,
        SaveWorkScheduleMasterRequest request,
        CancellationToken cancellationToken) => SaveWorkSchedule(id, request, cancellationToken);

    private async Task<ActionResult<WorkScheduleMasterDto>> SaveWorkSchedule(
        long? id,
        SaveWorkScheduleMasterRequest request,
        CancellationToken cancellationToken)
    {
        if (!await CanSave(id, request.IsActive, cancellationToken)) return Forbid();

        var code = request.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        var nameTh = request.NameTh?.Trim() ?? string.Empty;
        var nameEn = NullIfEmpty(request.NameEn);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7));
        if (code.Length is < 1 or > 100 || nameTh.Length is < 1 or > 250 ||
            nameEn?.Length > 250 || request.DisplayOrder < 0 ||
            request.EffectiveFrom < today || request.Days is null ||
            request.Days.Count is < 1 or > 7 ||
            request.Days.Select(day => day.IsoDayOfWeek).Distinct().Count() != request.Days.Count ||
            request.Days.Any(day => day.IsoDayOfWeek is < 1 or > 7 ||
                day.StartTime >= day.BreakStartTime ||
                day.BreakStartTime >= day.BreakEndTime ||
                day.BreakEndTime >= day.EndTime))
            return BadRequest("กรุณากำหนดรหัส ชื่อ วันที่เริ่มใช้ และเวลางาน/พักให้ถูกต้อง โดยวันที่เริ่มใช้ต้องไม่ย้อนหลัง");

        if (await HasWorkScheduleNameConflict(id, code, nameTh, cancellationToken))
            return Conflict("รหัสหรือชื่อเวลาทำงานนี้ซ้ำกับตารางงานอื่นหรือชื่อเดิมที่เคยใช้");

        const string insertMasterSql = """
            INSERT INTO public.system_master_items
                (category_code, item_code, name_th, name_en, display_order, is_active)
            VALUES ('WORK_SCHEDULE', @code, @name_th, @name_en, @display_order, @is_active)
            RETURNING id
            """;
        const string updateMasterSql = """
            UPDATE public.system_master_items SET
                item_code = @code, name_th = @name_th, name_en = @name_en,
                display_order = @display_order, is_active = @is_active
            WHERE id = @id AND category_code = 'WORK_SCHEDULE'
            RETURNING id
            """;
        const string saveVersionSql = """
            INSERT INTO public.work_schedule_versions
                (master_item_id, effective_from, treat_eight_hour_leave_as_full_day)
            VALUES (@master_item_id, @effective_from, @treat_eight_hour_leave_as_full_day)
            ON CONFLICT (master_item_id, effective_from) DO UPDATE
                SET updated_at = CURRENT_TIMESTAMP,
                    treat_eight_hour_leave_as_full_day = EXCLUDED.treat_eight_hour_leave_as_full_day
            RETURNING id
            """;
        const string insertDaySql = """
            INSERT INTO public.work_schedule_days
                (version_id, iso_day_of_week, start_time, end_time, break_start_time, break_end_time)
            VALUES (@version_id, @iso_day_of_week, @start_time, @end_time,
                    @break_start_time, @break_end_time)
            """;

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            long savedId;
            await using (var command = new NpgsqlCommand(id.HasValue ? updateMasterSql : insertMasterSql,
                             connection, transaction))
            {
                if (id.HasValue) command.Parameters.AddWithValue("id", id.Value);
                command.Parameters.AddWithValue("code", code);
                command.Parameters.AddWithValue("name_th", nameTh);
                command.Parameters.Add(new NpgsqlParameter<string?>("name_en", nameEn));
                command.Parameters.AddWithValue("display_order", request.DisplayOrder);
                command.Parameters.AddWithValue("is_active", request.IsActive);
                var value = await command.ExecuteScalarAsync(cancellationToken);
                if (value is null)
                    return NotFound();
                savedId = (long)value;
            }

            long versionId;
            await using (var command = new NpgsqlCommand(saveVersionSql, connection, transaction))
            {
                command.Parameters.AddWithValue("master_item_id", savedId);
                command.Parameters.AddWithValue("effective_from", request.EffectiveFrom);
                command.Parameters.AddWithValue(
                    "treat_eight_hour_leave_as_full_day", request.TreatEightHourLeaveAsFullDay);
                versionId = (long)(await command.ExecuteScalarAsync(cancellationToken))!;
            }

            await using (var command = new NpgsqlCommand(
                             "DELETE FROM public.work_schedule_days WHERE version_id = @version_id",
                             connection, transaction))
            {
                command.Parameters.AddWithValue("version_id", versionId);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var day in request.Days)
            {
                await using var command = new NpgsqlCommand(insertDaySql, connection, transaction);
                command.Parameters.AddWithValue("version_id", versionId);
                command.Parameters.AddWithValue("iso_day_of_week", (short)day.IsoDayOfWeek);
                command.Parameters.AddWithValue("start_time", day.StartTime);
                command.Parameters.AddWithValue("end_time", day.EndTime);
                command.Parameters.AddWithValue("break_start_time", day.BreakStartTime);
                command.Parameters.AddWithValue("break_end_time", day.BreakEndTime);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            var saved = await LoadWorkSchedules(savedId, true, cancellationToken);
            return Ok(saved.Single());
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("รหัสตารางงานนี้มีอยู่แล้ว");
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.CheckViolation)
        {
            return BadRequest("ช่วงเวลาทำงานหรือเวลาพักไม่ถูกต้อง");
        }
    }

    private async Task<IReadOnlyList<WorkScheduleMasterDto>> LoadWorkSchedules(
        long? id,
        bool includeInactive,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT item.id, item.item_code, item.name_th, item.name_en,
                   item.display_order, item.is_active,
                   COALESCE(version.effective_from, DATE '1900-01-01'),
                   GREATEST(item.updated_at, version.updated_at),
                   day.iso_day_of_week, day.start_time, day.end_time,
                   day.break_start_time, day.break_end_time,
                   COALESCE(version.treat_eight_hour_leave_as_full_day, FALSE)
            FROM public.system_master_items item
            LEFT JOIN LATERAL
            (
                SELECT id, effective_from, updated_at, treat_eight_hour_leave_as_full_day
                FROM public.work_schedule_versions
                WHERE master_item_id = item.id
                ORDER BY effective_from DESC
                LIMIT 1
            ) version ON TRUE
            LEFT JOIN public.work_schedule_days day ON day.version_id = version.id
            WHERE item.category_code = 'WORK_SCHEDULE'
              AND (@include_inactive OR item.is_active = TRUE)
              AND (@id IS NULL OR item.id = @id)
            ORDER BY item.display_order, item.name_th, item.id, day.iso_day_of_week
            """;
        var result = new List<WorkScheduleMasterDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("include_inactive", includeInactive);
        command.Parameters.Add(new NpgsqlParameter<long?>("id", id));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var masterId = reader.GetInt64(0);
            if (result.Count == 0 || result[^1].Id != masterId)
            {
                result.Add(new WorkScheduleMasterDto(
                    masterId, reader.GetString(1), reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetInt32(4), reader.GetBoolean(5),
                    reader.GetFieldValue<DateOnly>(6), new List<WorkScheduleDayDto>(),
                    reader.GetFieldValue<DateTimeOffset>(7), reader.GetBoolean(13)));
            }

            if (!reader.IsDBNull(8))
            {
                ((List<WorkScheduleDayDto>)result[^1].Days).Add(new WorkScheduleDayDto(
                    reader.GetInt16(8), reader.GetFieldValue<TimeOnly>(9),
                    reader.GetFieldValue<TimeOnly>(10), reader.GetFieldValue<TimeOnly>(11),
                    reader.GetFieldValue<TimeOnly>(12)));
            }
        }
        return result;
    }

    private async Task<bool> HasWorkScheduleNameConflict(
        long? id,
        string code,
        string nameTh,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS
            (
                SELECT 1
                FROM public.system_master_items item
                WHERE item.category_code = 'WORK_SCHEDULE'
                  AND item.id IS DISTINCT FROM @id
                  AND (LOWER(item.item_code) IN (LOWER(@code), LOWER(@name_th))
                       OR LOWER(item.name_th) IN (LOWER(@code), LOWER(@name_th)))
                UNION ALL
                SELECT 1
                FROM public.work_schedule_aliases alias
                WHERE alias.master_item_id IS DISTINCT FROM @id
                  AND LOWER(alias.alias_value) IN (LOWER(@code), LOWER(@name_th))
            )
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.Add(new NpgsqlParameter<long?>("id", id));
        command.Parameters.AddWithValue("code", code);
        command.Parameters.AddWithValue("name_th", nameTh);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    [HttpGet("attendance-event-types")]
    public async Task<ActionResult<IReadOnlyList<AttendanceEventTypeMasterDto>>> GetAttendanceEventTypes(
        [FromQuery] bool includeInactive = true,
        CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT id, code, name_th, name_en, counts_as_work_time,
                   display_order, is_active, updated_at, allow_coverage_with_office_scan
            FROM public.attendance_event_types
            WHERE (@include_inactive OR is_active = TRUE)
            ORDER BY display_order, name_th, id
            """;
        var result = new List<AttendanceEventTypeMasterDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("include_inactive", includeInactive);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(ReadAttendanceEventType(reader));
        return Ok(result);
    }

    [HttpPost("attendance-event-types")]
    public Task<ActionResult<AttendanceEventTypeMasterDto>> CreateAttendanceEventType(
        SaveAttendanceEventTypeMasterRequest request,
        CancellationToken cancellationToken) => SaveAttendanceEventType(null, request, cancellationToken);

    [HttpPut("attendance-event-types/{id:long}")]
    public Task<ActionResult<AttendanceEventTypeMasterDto>> UpdateAttendanceEventType(
        long id,
        SaveAttendanceEventTypeMasterRequest request,
        CancellationToken cancellationToken) => SaveAttendanceEventType(id, request, cancellationToken);

    private async Task<ActionResult<MasterDataItemDto>> SaveItem(
        long? id,
        SaveMasterDataItemRequest request,
        CancellationToken cancellationToken)
    {
        if (!await CanSave(id, request.IsActive, cancellationToken)) return Forbid();
        var category = request.CategoryCode?.Trim().ToUpperInvariant() ?? string.Empty;
        var code = request.ItemCode?.Trim().ToUpperInvariant() ?? string.Empty;
        if (category == "WORK_SCHEDULE")
            return BadRequest("กรุณาจัดการเวลาทำงานผ่านหน้ากำหนดตารางงาน");
        var maximumNameLength = category switch
        {
            "BRANCH" => 200,
            "CHECKLIST_TYPE" => 100,
            _ => 250
        };
        if (!IsGenericCategory(category) || string.IsNullOrWhiteSpace(code) ||
            string.IsNullOrWhiteSpace(request.NameTh) || request.DisplayOrder < 0)
            return BadRequest("กรุณากรอกรหัส ชื่อ และลำดับให้ถูกต้อง");
        if (request.NameTh.Trim().Length > maximumNameLength)
            return BadRequest($"ชื่อรายการต้องมีความยาวไม่เกิน {maximumNameLength} ตัวอักษร");
        if (id.HasValue)
        {
            var currentItem = await FindItem(id.Value, cancellationToken);
            if (currentItem?.CategoryCode == "REPORTING_TO_TYPE" &&
                (category != "REPORTING_TO_TYPE" || code != currentItem.ItemCode ||
                 (code == "LEAVE_APPROVE" && !request.IsActive)))
                return BadRequest("ประเภท Reporting To ที่มีอยู่แล้วเปลี่ยนรหัสหรือหมวดไม่ได้ และประเภทอนุมัติลาต้องเปิดใช้งาน");
        }

        var parentCategory = ParentCategory(category);
        var parentItemId = parentCategory is null ? null : request.ParentItemId;
        if (parentCategory is not null &&
            (!parentItemId.HasValue ||
             !await IsActiveParent(parentItemId.Value, parentCategory, cancellationToken)))
            return BadRequest($"กรุณาเลือกข้อมูลแม่ประเภท {parentCategory}");
        if (category == "POSITION" && parentItemId.HasValue &&
            !await IsDepartmentLinkedToActiveBusinessUnit(parentItemId.Value, cancellationToken))
            return BadRequest("แผนกที่เลือกยังไม่ได้ผูกกับ Business Unit ที่เปิดใช้งาน");

        const string insertSql = """
            INSERT INTO public.system_master_items
                (category_code, parent_item_id, item_code, name_th, name_en, display_order, is_active)
            VALUES (@category, @parent_item_id, @code, @name_th, @name_en, @display_order, @is_active)
            RETURNING id
            """;
        const string updateSql = """
            UPDATE public.system_master_items SET
                category_code = @category, item_code = @code,
                name_th = @name_th, name_en = @name_en,
                display_order = @display_order, is_active = @is_active,
                parent_item_id = @parent_item_id
            WHERE id = @id AND category_code <> 'WORK_SCHEDULE'
            RETURNING id
            """;
        try
        {
            await using var command = dataSource.CreateCommand(id.HasValue ? updateSql : insertSql);
            if (id.HasValue) command.Parameters.AddWithValue("id", id.Value);
            command.Parameters.AddWithValue("category", category);
            command.Parameters.Add(new NpgsqlParameter<long?>("parent_item_id", parentItemId));
            command.Parameters.AddWithValue("code", code);
            command.Parameters.AddWithValue("name_th", request.NameTh.Trim());
            command.Parameters.Add(new NpgsqlParameter<string?>("name_en", NullIfEmpty(request.NameEn)));
            command.Parameters.AddWithValue("display_order", request.DisplayOrder);
            command.Parameters.AddWithValue("is_active", request.IsActive);
            var savedId = (long?)await command.ExecuteScalarAsync(cancellationToken);
            if (!savedId.HasValue) return NotFound();
            return Ok(await FindItem(savedId.Value, cancellationToken));
        }
        catch (PostgresException exception) when (
            exception.SqlState == PostgresErrorCodes.UniqueViolation &&
            exception.ConstraintName is "ux_system_master_business_unit_name" or
                "ux_system_master_organization_child_name" or "ux_system_master_branch_checklist_name")
        {
            return Conflict(category switch
            {
                "BUSINESS_UNIT" => "ชื่อ Business Unit นี้มีอยู่แล้ว",
                "DEPARTMENT" => "ชื่อแผนกนี้มีอยู่แล้วใน Business Unit ที่เลือก",
                "POSITION" => "ชื่อตำแหน่งนี้มีอยู่แล้วในแผนกที่เลือก",
                "BRANCH" => "ชื่อ Branch นี้มีอยู่แล้ว",
                _ => "ชื่อประเภท Checklist นี้มีอยู่แล้ว"
            });
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("รหัสนี้มีอยู่ในหมวดข้อมูลแล้ว");
        }
    }

    private async Task<ActionResult<LeaveTypeMasterDto>> SaveLeaveType(
        long? id,
        SaveLeaveTypeMasterRequest request,
        CancellationToken cancellationToken)
    {
        if (!await CanSave(id, request.IsActive, cancellationToken)) return Forbid();
        var code = request.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(request.NameTh) ||
            request.DefaultHours < 0 || request.DefaultBonusDeductionPercent is < 0 or > 100)
            return BadRequest("กรุณากรอกรหัส ชื่อ และจำนวนชั่วโมงเริ่มต้นให้ถูกต้อง");

        const string insertSql = """
            INSERT INTO public.leave_types
                (code, name_th, default_hours, default_bonus_deduction_enabled,
                 default_bonus_deduction_percent, is_active)
            VALUES
                (@code, @name_th, @default_hours, @bonus_enabled,
                 @bonus_percent, @is_active)
            RETURNING id
            """;
        const string updateSql = """
            UPDATE public.leave_types SET
                code = @code, name_th = @name_th,
                default_hours = @default_hours,
                default_bonus_deduction_enabled = @bonus_enabled,
                default_bonus_deduction_percent = @bonus_percent,
                is_active = @is_active
            WHERE id = @id
            RETURNING id
            """;
        try
        {
            await using var command = dataSource.CreateCommand(id.HasValue ? updateSql : insertSql);
            if (id.HasValue) command.Parameters.AddWithValue("id", id.Value);
            command.Parameters.AddWithValue("code", code);
            command.Parameters.AddWithValue("name_th", request.NameTh.Trim());
            command.Parameters.AddWithValue("default_hours", request.DefaultHours);
            command.Parameters.AddWithValue("bonus_enabled", request.DefaultBonusDeductionEnabled);
            command.Parameters.AddWithValue(
                "bonus_percent",
                request.DefaultBonusDeductionEnabled ? request.DefaultBonusDeductionPercent : 0);
            command.Parameters.AddWithValue("is_active", request.IsActive);
            var savedId = (long?)await command.ExecuteScalarAsync(cancellationToken);
            if (!savedId.HasValue) return NotFound();
            return Ok(await FindLeaveType(savedId.Value, cancellationToken));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("รหัสประเภทการลานี้มีอยู่แล้ว");
        }
    }

    private async Task<ActionResult<AttendanceEventTypeMasterDto>> SaveAttendanceEventType(
        long? id,
        SaveAttendanceEventTypeMasterRequest request,
        CancellationToken cancellationToken)
    {
        if (!await CanSave(id, request.IsActive, cancellationToken)) return Forbid();
        var code = request.Code?.Trim().ToUpperInvariant() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(request.NameTh) ||
            request.DisplayOrder < 0)
            return BadRequest("กรุณากรอกรหัส ชื่อ และลำดับแสดงผลให้ถูกต้อง");

        const string insertSql = """
            INSERT INTO public.attendance_event_types
                (code, name_th, name_en, counts_as_work_time, display_order, is_active, allow_coverage_with_office_scan)
            VALUES
                (@code, @name_th, @name_en, @counts_as_work_time, @display_order, @is_active,
                 COALESCE(@allow_coverage_with_office_scan, FALSE))
            RETURNING id
            """;
        const string updateSql = """
            UPDATE public.attendance_event_types SET
                code = @code, name_th = @name_th, name_en = @name_en,
                counts_as_work_time = @counts_as_work_time,
                allow_coverage_with_office_scan = COALESCE(@allow_coverage_with_office_scan, allow_coverage_with_office_scan),
                display_order = @display_order, is_active = @is_active
            WHERE id = @id
            RETURNING id
            """;
        try
        {
            await using var command = dataSource.CreateCommand(id.HasValue ? updateSql : insertSql);
            if (id.HasValue) command.Parameters.AddWithValue("id", id.Value);
            command.Parameters.AddWithValue("code", code);
            command.Parameters.AddWithValue("name_th", request.NameTh.Trim());
            command.Parameters.Add(new NpgsqlParameter<string?>("name_en", NullIfEmpty(request.NameEn)));
            command.Parameters.AddWithValue("counts_as_work_time", request.CountsAsWorkTime);
            command.Parameters.Add(new NpgsqlParameter<bool?>("allow_coverage_with_office_scan", request.AllowCoverageWithOfficeScan));
            command.Parameters.AddWithValue("display_order", request.DisplayOrder);
            command.Parameters.AddWithValue("is_active", request.IsActive);
            var savedId = (long?)await command.ExecuteScalarAsync(cancellationToken);
            if (!savedId.HasValue) return NotFound();
            return Ok(await FindAttendanceEventType(savedId.Value, cancellationToken));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict("รหัสประเภท Event นี้มีอยู่แล้ว");
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return Conflict("ไม่สามารถเปลี่ยนรหัสประเภท Event ที่ถูกใช้งานแล้วได้");
        }
    }

    private async Task<MasterDataItemDto?> FindItem(long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT item.id, item.category_code, item.item_code, item.name_th, item.name_en,
                   item.display_order, item.is_active, item.parent_item_id,
                   parent.name_th, item.updated_at,
                   grandparent.id, grandparent.name_th
            FROM public.system_master_items item
            LEFT JOIN public.system_master_items parent ON parent.id = item.parent_item_id
            LEFT JOIN public.system_master_items grandparent ON grandparent.id = parent.parent_item_id
            WHERE item.id = @id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new MasterDataItemDto(
            reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.GetInt32(5), reader.GetBoolean(6),
            reader.IsDBNull(7) ? null : reader.GetInt64(7),
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetFieldValue<DateTimeOffset>(9))
        {
            GrandparentItemId = reader.IsDBNull(10) ? null : reader.GetInt64(10),
            GrandparentItemName = reader.IsDBNull(11) ? null : reader.GetString(11)
        };
    }

    private async Task<LeaveTypeMasterDto?> FindLeaveType(long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, code, name_th, default_hours,
                   default_bonus_deduction_enabled, default_bonus_deduction_percent,
                   is_active, updated_at
            FROM public.leave_types WHERE id = @id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken)) return null;
        return new LeaveTypeMasterDto(
            reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
            reader.GetDecimal(3), reader.GetBoolean(4), reader.GetDecimal(5),
            reader.GetBoolean(6), reader.GetFieldValue<DateTimeOffset>(7));
    }

    private async Task<AttendanceEventTypeMasterDto?> FindAttendanceEventType(
        long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, code, name_th, name_en, counts_as_work_time,
                   display_order, is_active, updated_at, allow_coverage_with_office_scan
            FROM public.attendance_event_types
            WHERE id = @id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadAttendanceEventType(reader) : null;
    }

    private static AttendanceEventTypeMasterDto ReadAttendanceEventType(NpgsqlDataReader reader) => new(
        reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetBoolean(4),
        reader.GetInt32(5), reader.GetBoolean(6), reader.GetFieldValue<DateTimeOffset>(7), reader.GetBoolean(8));

    private static bool IsGenericCategory(string? category) =>
        Categories.Any(item => !item.IsLeaveType && !item.IsAttendanceEventType &&
            ProductMasterColumns(item.Code) is null &&
            string.Equals(item.Code, category?.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string? ParentCategory(string category) => category switch
    {
        "DEPARTMENT" => "BUSINESS_UNIT",
        "POSITION" => "DEPARTMENT",
        "DISTRICT" => "PROVINCE",
        "SUBDISTRICT" => "DISTRICT",
        "POSTAL_CODE" => "SUBDISTRICT",
        _ => null
    };

    private async Task<bool> IsDepartmentLinkedToActiveBusinessUnit(
        long departmentId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS
            (
                SELECT 1
                FROM public.system_master_items department
                JOIN public.system_master_items business_unit
                  ON business_unit.id = department.parent_item_id
                 AND business_unit.category_code = 'BUSINESS_UNIT'
                 AND business_unit.is_active = TRUE
                WHERE department.id = @department_id
                  AND department.category_code = 'DEPARTMENT'
                  AND department.is_active = TRUE
            )
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("department_id", departmentId);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<bool> IsActiveParent(long id, string category, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS
            (
                SELECT 1 FROM public.system_master_items
                WHERE id = @id AND category_code = @category AND is_active = TRUE
            )
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("category", category);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private async Task<bool> CanSave(long? id, bool isActive, CancellationToken cancellationToken)
    {
        var employeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        var action = !id.HasValue ? "CREATE" : isActive ? "EDIT" : "DEACTIVATE";
        return !string.IsNullOrWhiteSpace(employeeId) &&
               await pageAccessService.HasAccess(employeeId, "SYSTEM_MASTER_DATA", cancellationToken) &&
               await actionPermissionService.HasPermission(employeeId, "SYSTEM_MASTER_DATA", action, cancellationToken);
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
