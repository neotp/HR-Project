using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.Api.Controllers;

// A deliberately narrow export contract for other systems. Do not expose the full
// employee model here: it contains personal and employment data not requested by consumers.
[ApiController]
[Route("api/integrations/employees")]
[Authorize(Policy = "EmployeeIntegrationRead")]
public sealed class EmployeeIntegrationController(NpgsqlDataSource dataSource) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<EmployeeIntegrationPage>> Get(
        [FromQuery] string? employeeCode,
        [FromQuery] int? page = null,
        [FromQuery] int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var usePagination = page.HasValue || pageSize.HasValue;
        var pageNumber = page ?? 1;
        var requestedPageSize = pageSize ?? 100;
        var offset = (pageNumber - 1L) * requestedPageSize;
        if (pageNumber < 1 || requestedPageSize is < 1 or > 200 || offset > int.MaxValue)
            return BadRequest("page ต้องมากกว่า 0 และ pageSize ต้องอยู่ระหว่าง 1–200");

        var code = employeeCode?.Trim();
        if (employeeCode is not null && string.IsNullOrEmpty(code))
            return BadRequest("employeeCode ต้องไม่เป็นค่าว่าง");

        const string employeeSql = """
            SELECT e.id, e.employee_code,
                   COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                            NULLIF(BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th)), '')),
                   COALESCE(NULLIF(BTRIM(b.full_name_en), ''),
                            NULLIF(BTRIM(CONCAT_WS(' ', b.first_name_en, b.last_name_en)), '')),
                   NULLIF(BTRIM(b.email_address), ''),
                   NULLIF(BTRIM(c.internal_extension), ''),
                   NULLIF(BTRIM(c.business_unit), ''),
                   NULLIF(BTRIM(c.department), ''),
                   NULLIF(BTRIM(c.position_name), ''),
                   NULLIF(BTRIM(c.supervisor_employee_id), ''),
                   COALESCE(NULLIF(BTRIM(sb.full_name_th), ''), NULLIF(BTRIM(c.supervisor_name), '')),
                   COALESCE(NULLIF((
                       SELECT string_agg(DISTINCT brand.brand_name, ', ' ORDER BY brand.brand_name)
                       FROM public.employee_product_targets target
                       JOIN public.brands brand ON brand.id = target.brand_id
                       WHERE target.employee_id = e.id AND target.is_current = TRUE AND brand.is_active = TRUE
                   ), ''), (
                       SELECT string_agg(brand.brand_name, ', ' ORDER BY relation.display_order, brand.display_order, brand.brand_name)
                       FROM public.employee_brands relation
                       JOIN public.brands brand ON brand.id = relation.brand_id
                       WHERE relation.employee_id = e.id AND brand.is_active = TRUE
                   ), ''),
                   COALESCE(comm_groups.names, ''),
                   comm_groups.target_keys,
                   COALESCE((
                       SELECT string_agg(DISTINCT product_bu.product_business_unit_name, ', '
                                         ORDER BY product_bu.product_business_unit_name)
                       FROM public.employee_product_targets target
                       JOIN public.product_business_units product_bu ON product_bu.id = target.product_business_unit_id
                       WHERE target.employee_id = e.id AND target.is_current = TRUE AND product_bu.is_active = TRUE
                   ), ''),
                   NULLIF(BTRIM(b.email_alias), '')
            FROM public.employees e
            LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
            LEFT JOIN public.employee_company_info c ON c.employee_id = e.id
            LEFT JOIN public.employees supervisor ON supervisor.employee_code = c.supervisor_employee_id
            LEFT JOIN public.employee_basic_info sb ON sb.employee_id = supervisor.id
            CROSS JOIN LATERAL (
                WITH current_groups AS (
                    SELECT DISTINCT comm.id,comm.comm_group_name AS name,comm.commgrp_target_key AS legacy_key
                    FROM public.employee_product_targets target
                    JOIN public.comm_groups comm ON comm.id = target.comm_group_id
                    WHERE target.employee_id = e.id AND target.is_current = TRUE AND comm.is_active = TRUE
                ),
                selected_groups AS (
                    SELECT id,name,legacy_key FROM current_groups
                    UNION
                    SELECT comm.id,comm.comm_group_name,comm.commgrp_target_key
                    FROM public.employee_comm_groups relation
                    JOIN public.comm_groups comm ON comm.id = relation.comm_group_id
                    WHERE relation.employee_id = e.id AND comm.is_active = TRUE
                      AND NOT EXISTS (SELECT 1 FROM current_groups)
                ),
                selected_keys AS (
                    SELECT key.target_key
                    FROM selected_groups selected
                    JOIN public.comm_group_target_keys key ON key.comm_group_id=selected.id
                    UNION
                    SELECT legacy_key FROM selected_groups WHERE NULLIF(BTRIM(legacy_key),'') IS NOT NULL
                )
                SELECT (SELECT string_agg(DISTINCT name, ', ' ORDER BY name) FROM selected_groups) AS names,
                       COALESCE((SELECT string_agg(target_key, ', ' ORDER BY target_key) FROM selected_keys),'') AS target_keys
            ) comm_groups
            WHERE e.is_active = TRUE
              AND (@employee_code IS NULL OR e.employee_code = @employee_code)
            ORDER BY e.employee_code, e.id
            """;

        var employees = new List<EmployeeIntegrationItem>();
        await using (var command = dataSource.CreateCommand(
            usePagination ? employeeSql + "\nLIMIT @limit OFFSET @offset" : employeeSql))
        {
            command.Parameters.Add(new NpgsqlParameter("employee_code", NpgsqlDbType.Varchar)
            {
                Value = (object?)code ?? DBNull.Value
            });
            if (usePagination)
            {
                command.Parameters.AddWithValue("limit", requestedPageSize + 1);
                command.Parameters.AddWithValue("offset", (int)offset);
            }
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var supervisorCode = Text(reader, 9);
                var supervisorName = Text(reader, 10);
                employees.Add(new EmployeeIntegrationItem(
                    reader.GetInt64(0), reader.GetString(1), Text(reader, 2), Text(reader, 3),
                    Text(reader, 4), Text(reader, 5), Text(reader, 6), Text(reader, 7),
                    Text(reader, 8),
                    supervisorCode is not null || supervisorName is not null
                        ? new EmployeeIntegrationPerson(supervisorCode, supervisorName)
                        : null,
                    reader.GetString(11), reader.GetString(12), reader.GetString(13), reader.GetString(14),
                    Text(reader, 15)));
            }
        }

        var hasMore = usePagination && employees.Count > requestedPageSize;
        if (hasMore) employees.RemoveAt(employees.Count - 1);
        var responsePageSize = usePagination ? requestedPageSize : employees.Count;
        if (employees.Count == 0)
            return Ok(new EmployeeIntegrationPage(pageNumber, responsePageSize, false, []));

        const string reportingSql = """
            SELECT type.item_code, type.name_th, type.name_en,
                   relation.employee_id, approver.employee_code,
                   COALESCE(NULLIF(BTRIM(approver_basic.full_name_th), ''),
                            NULLIF(BTRIM(approver_basic.full_name_en), ''))
            FROM public.system_master_items type
            LEFT JOIN public.employee_reporting_to relation
                   ON relation.reporting_type_id = type.id
                  AND relation.employee_id = ANY(@employee_ids)
            LEFT JOIN public.employees approver ON approver.id = relation.approver_employee_id
            LEFT JOIN public.employee_basic_info approver_basic ON approver_basic.employee_id = approver.id
            WHERE type.category_code = 'REPORTING_TO_TYPE' AND type.is_active = TRUE
            ORDER BY type.display_order, type.id, relation.employee_id
            """;

        var reportingTypes = new List<ReportingType>();
        var assignments = new Dictionary<(long EmployeeId, string TypeCode), EmployeeIntegrationPerson>();
        await using (var command = dataSource.CreateCommand(reportingSql))
        {
            command.Parameters.AddWithValue("employee_ids", employees.Select(item => item.DatabaseId).ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var typeCode = reader.GetString(0);
                if (reportingTypes.Count == 0 || reportingTypes[^1].Code != typeCode)
                    reportingTypes.Add(new ReportingType(typeCode, reader.GetString(1), Text(reader, 2)));
                if (!reader.IsDBNull(3) && !reader.IsDBNull(4))
                    assignments[(reader.GetInt64(3), typeCode)] = new EmployeeIntegrationPerson(
                        reader.GetString(4), Text(reader, 5));
            }
        }

        var result = employees.Select(employee => new EmployeeIntegrationEmployee(
            employee.EmployeeCode, employee.NameTh, employee.NameEn, employee.Email,
            employee.Extension, employee.BusinessUnit, employee.Department, employee.Position,
            employee.Supervisor,
            reportingTypes.Select(type => new EmployeeIntegrationReportingTo(
                type.Code, type.NameTh, type.NameEn,
                assignments.GetValueOrDefault((employee.DatabaseId, type.Code)))).ToArray(),
            employee.Brand, employee.CommGroup, employee.CommGroupTargetKey, employee.BuBrand,
            employee.LotusNotesEmail
        )).ToArray();
        return Ok(new EmployeeIntegrationPage(pageNumber, responsePageSize, hasMore, result));
    }

    private static string? Text(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private sealed record ReportingType(string Code, string NameTh, string? NameEn);
    private sealed record EmployeeIntegrationItem(
        long DatabaseId, string EmployeeCode, string? NameTh, string? NameEn,
        string? Email, string? Extension, string? BusinessUnit, string? Department,
        string? Position, EmployeeIntegrationPerson? Supervisor, string Brand, string CommGroup,
        string CommGroupTargetKey, string BuBrand, string? LotusNotesEmail);
}

public sealed record EmployeeIntegrationPage(
    int Page, int PageSize, bool HasMore, IReadOnlyList<EmployeeIntegrationEmployee> Items);

public sealed record EmployeeIntegrationEmployee(
    string EmployeeCode, string? NameTh, string? NameEn, string? Email,
    string? Extension, string? BusinessUnit, string? Department, string? Position,
    EmployeeIntegrationPerson? Supervisor,
    IReadOnlyList<EmployeeIntegrationReportingTo> ReportingTo,
    string Brand = "", string CommGroup = "", string CommGroupTargetKey = "", string BuBrand = "",
    string? LotusNotesEmail = null);

public sealed record EmployeeIntegrationPerson(string? EmployeeCode, string? Name);

public sealed record EmployeeIntegrationReportingTo(
    string TypeCode, string NameTh, string? NameEn, EmployeeIntegrationPerson? Person);
