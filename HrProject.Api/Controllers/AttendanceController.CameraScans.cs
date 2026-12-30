using System.Data;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Npgsql;

namespace HrProject.Api.Controllers;

public sealed partial class AttendanceController
{
    private const int CameraScanPageSize = 100;

    [HttpGet("camera-scans")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<ActionResult<AttendanceCameraScanSearchResult>> SearchCameraScans(
        [FromQuery] string employeeId,
        [FromQuery] DateOnly? startDate, [FromQuery] TimeOnly? startTime,
        [FromQuery] DateOnly? endDate, [FromQuery] TimeOnly? endTime,
        [FromQuery] int page, [FromServices] IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        var actor = await GetAuthenticatedEmployee(cancellationToken);
        if (actor is null) return Unauthorized();
        if (!await pageAccessService.HasAccess(actor.Value.EmployeeId, "ATTENDANCE_CAMERA_SCANS", cancellationToken))
            return Forbid();

        if (string.IsNullOrWhiteSpace(employeeId) || employeeId.Length > 50 ||
            startDate is not { } fromDate || endDate is not { } toDate ||
            startTime is not { } fromTime || endTime is not { } toTime ||
            toDate == DateOnly.MaxValue || page < 1 ||
            page > int.MaxValue / CameraScanPageSize)
            return BadRequest("กรุณาระบุพนักงานและช่วงวัน–เวลาที่ถูกต้อง");

        var from = fromDate.ToDateTime(fromTime);
        var to = toDate.ToDateTime(toTime);
        if (to < from) return BadRequest("กรุณาระบุวัน–เวลาสิ้นสุดตั้งแต่วัน–เวลาเริ่มต้นขึ้นไป");

        // The time inputs select whole minutes, including the final minute.
        to = to.AddTicks(-(to.Ticks % TimeSpan.TicksPerMinute)).AddMinutes(1);
        var connectionString = configuration.GetConnectionString("HikvisionDatabase");
        if (string.IsNullOrWhiteSpace(connectionString))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ยังไม่ได้ตั้งค่าการเชื่อมต่อฐานข้อมูล Hikvision");

        var source = await GetHikvisionSearchSource(employeeId.Trim(), cancellationToken);
        if (source is null) return NotFound("ไม่พบรหัสพนักงาน");
        if (source.Schema is not { } schema || source.Table is not { } table)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ยังไม่มีข้อมูลตารางต้นทาง Hikvision จาก Worker");

        try
        {
            var scans = await ReadHikvisionScans(connectionString, schema, table, source.EmployeeCodes,
                from, to, (page - 1) * CameraScanPageSize, cancellationToken);
            var hasMore = scans.Count > CameraScanPageSize;
            if (hasMore) scans.RemoveAt(CameraScanPageSize);
            return Ok(new AttendanceCameraScanSearchResult(scans, hasMore));
        }
        catch (SqlException exception)
        {
            logger.LogWarning("Hikvision scan lookup failed with SQL Server error {SqlErrorNumber}.", exception.Number);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "ค้นหาจากฐานข้อมูล Hikvision ไม่สำเร็จ กรุณาลองอีกครั้ง");
        }
    }

    private async Task<HikvisionSearchSource?> GetHikvisionSearchSource(string employeeId, CancellationToken token)
    {
        // A real short employee code takes precedence over the six-digit alias, like Worker mapping.
        const string sql = """
            SELECT state.source_schema, state.source_table, ARRAY(
                SELECT employee.employee_code
                UNION ALL
                SELECT candidate.source_id
                FROM generate_series(1, 5) AS lengths(width)
                CROSS JOIN LATERAL (SELECT right(employee.employee_code, lengths.width) AS source_id) candidate
                WHERE employee.employee_code ~ '^0[0-9]{5}$'
                  AND lpad(candidate.source_id, 6, '0') = employee.employee_code
                  AND NOT EXISTS (SELECT 1 FROM public.employees exact WHERE exact.employee_code = candidate.source_id)
            )
            FROM public.employees employee
            LEFT JOIN public.attendance_sync_states state ON state.source_system = 'HIKVISION'
            WHERE employee.employee_code = @employee_id
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", employeeId);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetFieldValue<string[]>(2));
    }

    private static async Task<List<AttendanceCameraScanDto>> ReadHikvisionScans(
        string connectionString, string schema, string table, string[] employeeCodes,
        DateTime from, DateTime to, int offset, CancellationToken token)
    {
        await using var source = new SqlConnection(connectionString);
        await source.OpenAsync(token);
        using var quoting = new SqlCommandBuilder();
        var qualifiedTable = $"{quoting.QuoteIdentifier(schema)}.{quoting.QuoteIdentifier(table)}";
        var idParameters = string.Join(", ", employeeCodes.Select((_, index) => $"@employee_id_{index}"));
        var sql = $"""
            SELECT DISTINCT CONVERT(datetime2, [datetime]) AS captured_at,
                            CONVERT(nvarchar(300), [DeviceNo]) AS device_no
            FROM {qualifiedTable}
            WHERE [datetime] >= @from AND [datetime] < @to
              AND LTRIM(RTRIM(CONVERT(nvarchar(50), [ID]))) COLLATE Latin1_General_100_BIN2 IN ({idParameters})
            ORDER BY captured_at, device_no
            OFFSET @offset ROWS FETCH NEXT @limit ROWS ONLY
            """;
        await using var command = new SqlCommand(sql, source) { CommandTimeout = 30 };
        command.Parameters.Add("from", SqlDbType.DateTime2).Value = from;
        command.Parameters.Add("to", SqlDbType.DateTime2).Value = to;
        command.Parameters.Add("limit", SqlDbType.Int).Value = CameraScanPageSize + 1;
        command.Parameters.Add("offset", SqlDbType.Int).Value = offset;
        for (var index = 0; index < employeeCodes.Length; index++)
            command.Parameters.Add($"employee_id_{index}", SqlDbType.NVarChar, 50).Value = employeeCodes[index];

        await using var reader = await command.ExecuteReaderAsync(token);
        var scans = new List<AttendanceCameraScanDto>();
        while (await reader.ReadAsync(token))
            scans.Add(new(reader.GetDateTime(0), "HIKVISION", reader.IsDBNull(1) ? null : reader.GetString(1)));
        return scans;
    }

    private sealed record HikvisionSearchSource(string? Schema, string? Table, string[] EmployeeCodes);
}
