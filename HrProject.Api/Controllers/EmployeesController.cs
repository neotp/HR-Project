using System.Globalization;
using System.Text.Json;
using HrProject.Api.Services;
using HrProject.Shared.Models;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace HrProject.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed partial class EmployeesController(
    NpgsqlDataSource dataSource,
    PageActionPermissionService actionPermissionService,
    PageAccessService pageAccessService,
    IConfiguration configuration,
    LotusNotesOutboxSignal lotusNotesOutboxSignal) : ControllerBase
{
    private const string ListResponsibilityProvince = """
        COALESCE(NULLIF((
            SELECT string_agg(master.name_th, ', ' ORDER BY link.display_order, master.display_order, master.name_th)
            FROM public.employee_responsibility_provinces link
            JOIN public.system_master_items master ON master.id = link.province_id
            WHERE link.employee_id = e.id
        ), ''), c.responsibility_province)
        """;

    private const string ListBrands = """
        COALESCE(NULLIF((
            SELECT string_agg(DISTINCT brand.brand_name, ', ' ORDER BY brand.brand_name)
            FROM public.employee_product_targets target
            JOIN public.brands brand ON brand.id=target.brand_id
            WHERE target.employee_id=e.id AND target.is_current=TRUE AND brand.is_active=TRUE
        ), ''), (
            SELECT string_agg(brand.brand_name, ', ' ORDER BY relation.display_order, brand.display_order, brand.brand_name)
            FROM public.employee_brands relation
            JOIN public.brands brand ON brand.id = relation.brand_id
            WHERE relation.employee_id = e.id AND brand.is_active = TRUE
        ), '')
        """;

    private const string ListCommGroups = """
        COALESCE(NULLIF((
            SELECT string_agg(DISTINCT comm_group.comm_group_name, ', ' ORDER BY comm_group.comm_group_name)
            FROM public.employee_product_targets target
            JOIN public.comm_groups comm_group ON comm_group.id=target.comm_group_id
            WHERE target.employee_id=e.id AND target.is_current=TRUE AND comm_group.is_active=TRUE
        ), ''), (
            SELECT string_agg(comm_group.comm_group_name, ', ' ORDER BY relation.display_order, comm_group.display_order, comm_group.comm_group_name)
            FROM public.employee_comm_groups relation
            JOIN public.comm_groups comm_group ON comm_group.id = relation.comm_group_id
            WHERE relation.employee_id = e.id AND comm_group.is_active = TRUE
        ), '')
        """;

    private const string BaseSelect = $"""
        SELECT e.id, e.employee_code,
               b.title, b.first_name_th, b.last_name_th, b.full_name_th,
               b.first_name_en, b.last_name_en, b.full_name_en, b.nickname,
               COALESCE(b.email_address, '') AS email,
               b.personal_mobile, b.home_phone, b.profile_image_data,
               c.company_name, c.company_code, c.business_unit, c.division,
               c.department, c.section_name, c.position_name, c.job_code,
               c.supervisor_name, c.leave_approver_name, c.functional_supervisor_name,
               COALESCE(NULLIF(BTRIM(buddy.full_name_th), ''), c.buddy_name), c.employment_type, c.work_schedule, c.work_location,
               c.employee_status, c.internal_extension, c.direct_phone,
               c.company_mobile, c.mac_address, c.branch_code, c.branch_name,
               {ListResponsibilityProvince} AS responsibility_province,
               c.checklist_type, c.products_responsible,
               c.start_date, c.appointment_date, c.provident_fund_start_date,
               c.work_experience_type, c.has_company_parking, c.can_travel_upcountry,
               COALESCE(b.email_alias, '') AS lotus_notes_email,
               COALESCE(c.exclude_attendance_calculation, FALSE) AS exclude_attendance_calculation,
               COALESCE(c.supervisor_employee_id, '') AS supervisor_employee_id,
               COALESCE(c.leave_approver_employee_id, '') AS leave_approver_employee_id,
               {ListBrands} AS brands,
               {ListCommGroups} AS comm_groups,
               COALESCE(c.email2, '') AS email2,
               c.buddy_employee_id, c.last_working_date
        FROM public.employees e
        LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
        LEFT JOIN public.employee_company_info c ON c.employee_id = e.id
        LEFT JOIN public.employees buddy_employee ON buddy_employee.employee_code = c.buddy_employee_id
        LEFT JOIN public.employee_basic_info buddy ON buddy.employee_id = buddy_employee.id
        """;

    // List screens never display the full Base64 profile image. Avoid reading and
    // serializing it for every employee; the detail endpoint still returns it.
    private static readonly string BaseListSelect = BaseSelect.Replace(
        "b.profile_image_data", "NULL::text AS profile_image_data",
        StringComparison.Ordinal);

    private const string PageListSelect = $"""
        SELECT e.id, e.employee_code,
               COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                        BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th)), '') AS full_name,
               COALESCE(c.internal_extension, ''), c.start_date,
               COALESCE({ListResponsibilityProvince}, '') AS responsibility_province,
               {ListBrands} AS brands,
               {ListCommGroups} AS comm_groups,
               COALESCE((
                   SELECT array_agg(name ORDER BY name)
                   FROM (
                       SELECT DISTINCT brand.brand_name::text AS name
                       FROM public.employee_product_targets target
                       JOIN public.brands brand ON brand.id=target.brand_id
                       WHERE target.employee_id=e.id AND target.is_current=TRUE AND brand.is_active=TRUE
                   ) current_brand_names
               ), (
                   SELECT array_agg(brand.brand_name::text ORDER BY relation.display_order, brand.display_order, brand.brand_name)
                   FROM public.employee_brands relation
                   JOIN public.brands brand ON brand.id=relation.brand_id AND brand.is_active=TRUE
                   WHERE relation.employee_id=e.id
               ), ARRAY[]::text[]) AS brand_names,
               COALESCE((
                   SELECT array_agg(name ORDER BY name)
                   FROM (
                       SELECT DISTINCT comm.comm_group_name::text AS name
                       FROM public.employee_product_targets target
                       JOIN public.comm_groups comm ON comm.id=target.comm_group_id
                       WHERE target.employee_id=e.id AND target.is_current=TRUE AND comm.is_active=TRUE
                   ) current_comm_group_names
               ), (
                   SELECT array_agg(comm.comm_group_name::text ORDER BY relation.display_order, comm.display_order, comm.comm_group_name)
                   FROM public.employee_comm_groups relation
                   JOIN public.comm_groups comm ON comm.id=relation.comm_group_id AND comm.is_active=TRUE
                   WHERE relation.employee_id=e.id
               ), ARRAY[]::text[]) AS comm_group_names
        FROM public.employees e
        LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
        LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
        """;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<Employee>>> GetAll(CancellationToken cancellationToken)
    {
        var result = new List<Employee>();
        await using var command = dataSource.CreateCommand(
            BaseListSelect + """
                 WHERE e.is_active = TRUE
                   AND COALESCE(BTRIM(c.employee_status), '') <> 'ลาออก'
                 ORDER BY e.employee_code
                """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(RedactToBasic(ReadBaseEmployee(reader)));
        return Ok(result);
    }

    [HttpPost("paged")]
    public async Task<ActionResult<EmployeePagedResult>> GetPaged(
        EmployeeListFilterRequest request, CancellationToken cancellationToken)
    {
        var pageSize = Math.Clamp(request.PageSize, 1, 100);
        var requestedPage = Math.Max(1, request.Page);
        var keyword = request.Keyword?.Trim();

        await using var countCommand = dataSource.CreateCommand(
            "SELECT COUNT(*) FROM public.employees e " +
            "LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id " +
            "LEFT JOIN public.employee_company_info c ON c.employee_id=e.id " +
            BuildListWhere(!string.IsNullOrEmpty(keyword)));
        AddListFilterParameters(countCommand, request, keyword);
        var totalItems = Convert.ToInt32(await countCommand.ExecuteScalarAsync(cancellationToken));
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalItems / (double)pageSize));
        var page = Math.Min(requestedPage, totalPages);

        await using var command = dataSource.CreateCommand(
            PageListSelect + BuildListWhere(!string.IsNullOrEmpty(keyword)) + " ORDER BY e.employee_code LIMIT @limit OFFSET @offset");
        AddListFilterParameters(command, request, keyword);
        command.Parameters.AddWithValue("limit", pageSize);
        command.Parameters.AddWithValue("offset", (page - 1) * pageSize);
        var items = new List<EmployeeListItemDto>(pageSize);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            items.Add(new EmployeeListItemDto(
                checked((int)reader.GetInt64(0)), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? default : reader.GetFieldValue<DateOnly>(4),
                reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetFieldValue<string[]>(8), reader.GetFieldValue<string[]>(9)));

        return Ok(new EmployeePagedResult(items, totalItems, page, pageSize));
    }

    [HttpPost("filter-ids")]
    public async Task<ActionResult<IReadOnlyList<int>>> GetFilteredIds(
        EmployeeListFilterRequest request, CancellationToken cancellationToken)
    {
        var keyword = request.Keyword?.Trim();
        await using var command = dataSource.CreateCommand(
            "SELECT e.id FROM public.employees e " +
            "LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id " +
            "LEFT JOIN public.employee_company_info c ON c.employee_id=e.id " +
            BuildListWhere(!string.IsNullOrEmpty(keyword)) + " ORDER BY e.employee_code LIMIT 5001");
        AddListFilterParameters(command, request, keyword);
        var ids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) ids.Add(checked((int)reader.GetInt64(0)));
        if (ids.Count > 5000) return BadRequest("ดำเนินการได้ไม่เกิน 5,000 คนต่อครั้ง");
        return Ok(ids);
    }

    [HttpGet("lookup")]
    public async Task<ActionResult<IReadOnlyList<Employee>>> Lookup(
        [FromQuery] string? search, CancellationToken cancellationToken)
    {
        var term = (search ?? string.Empty).Trim();
        await using var command = dataSource.CreateCommand(BaseListSelect + $"""
             WHERE e.is_active = TRUE
               AND COALESCE(BTRIM(c.employee_status), '') <> 'ลาออก'
               AND (@search = '' OR
                    e.employee_code ILIKE '%' || @search || '%' OR
                    COALESCE(b.full_name_th, '') ILIKE '%' || @search || '%' OR
                    COALESCE(b.first_name_th, '') ILIKE '%' || @search || '%' OR
                    COALESCE(b.last_name_th, '') ILIKE '%' || @search || '%' OR
                    {EnglishNameMatches("@search")})
             ORDER BY e.employee_code
             LIMIT 50
            """);
        command.Parameters.AddWithValue("search", term);
        var result = new List<Employee>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(RedactToBasic(ReadBaseEmployee(reader)));
        return Ok(result);
    }

    private const string ListCompanyNameSql = "BTRIM(COALESCE(c.company_name, c.company_code, ''))";
    private const string ListCompanyFilterSql = $"(cardinality(@company)=0 OR {ListCompanyNameSql} = ANY(@company))";

    [HttpGet("filter-options")]
    public async Task<ActionResult<EmployeeListFilterOptions>> GetFilterOptions(
        [FromQuery] string[]? company,
        [FromQuery] string[]? businessUnit,
        [FromQuery] string[]? department,
        [FromQuery] string[]? position,
        [FromQuery] string[]? productBusinessUnit,
        [FromQuery] string[]? brand,
        [FromQuery] string[]? commGroup,
        CancellationToken cancellationToken)
    {
        var selectedCompany = NormalizeFilterValues(company);
        var selectedBusinessUnit = NormalizeFilterValues(businessUnit);
        var selectedDepartment = NormalizeFilterValues(department);
        var selectedPosition = NormalizeFilterValues(position);
        var selectedProductBusinessUnit = NormalizeFilterValues(productBusinessUnit);
        var selectedBrand = NormalizeFilterValues(brand);
        var selectedCommGroup = NormalizeFilterValues(commGroup);

        var companies = await ReadDistinctValuesWithParameters($"""
            SELECT DISTINCT {ListCompanyNameSql}
            FROM public.employees e JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE e.is_active=TRUE AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND {ListCompanyNameSql}<>''
              AND (cardinality(@bu)=0 OR BTRIM(c.business_unit) = ANY(@bu))
              AND (cardinality(@department)=0 OR BTRIM(c.department) = ANY(@department))
              AND (cardinality(@position)=0 OR BTRIM(c.position_name) = ANY(@position))
            ORDER BY 1
            """,
            [
                ("bu", selectedBusinessUnit),
                ("department", selectedDepartment),
                ("position", selectedPosition)
            ], cancellationToken);
        var businessUnits = await ReadDistinctValuesWithParameters($"""
            SELECT DISTINCT BTRIM(c.business_unit)
            FROM public.employees e JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE e.is_active=TRUE AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND COALESCE(BTRIM(c.business_unit),'')<>''
              AND {ListCompanyFilterSql}
              AND (cardinality(@department)=0 OR BTRIM(c.department) = ANY(@department))
              AND (cardinality(@position)=0 OR BTRIM(c.position_name) = ANY(@position))
            ORDER BY 1
            """,
            [
                ("company", selectedCompany),
                ("department", selectedDepartment),
                ("position", selectedPosition)
            ], cancellationToken);
        var departments = await ReadDistinctValuesWithParameters($"""
            SELECT DISTINCT BTRIM(c.department)
            FROM public.employees e JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE e.is_active=TRUE AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND COALESCE(BTRIM(c.department),'')<>''
              AND {ListCompanyFilterSql}
              AND (cardinality(@bu)=0 OR BTRIM(c.business_unit) = ANY(@bu))
              AND (cardinality(@position)=0 OR BTRIM(c.position_name) = ANY(@position))
            ORDER BY 1
            """,
            [
                ("company", selectedCompany),
                ("bu", selectedBusinessUnit),
                ("position", selectedPosition)
            ], cancellationToken);
        var positions = await ReadDistinctValuesWithParameters($"""
            SELECT DISTINCT BTRIM(c.position_name)
            FROM public.employees e JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE e.is_active=TRUE AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND COALESCE(BTRIM(c.position_name),'')<>''
              AND {ListCompanyFilterSql}
              AND (cardinality(@bu)=0 OR BTRIM(c.business_unit) = ANY(@bu))
              AND (cardinality(@department)=0 OR BTRIM(c.department) = ANY(@department))
            ORDER BY 1
            """,
            [
                ("company", selectedCompany),
                ("bu", selectedBusinessUnit),
                ("department", selectedDepartment)
            ], cancellationToken);
        var provinces = await ReadDistinctValuesWithParameters("""
            SELECT DISTINCT value FROM (
                SELECT BTRIM(master.name_th) AS value
                FROM public.employee_responsibility_provinces link
                JOIN public.employees e ON e.id=link.employee_id AND e.is_active=TRUE
                JOIN public.system_master_items master ON master.id=link.province_id
                LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
                WHERE COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
                UNION
                SELECT BTRIM(value) FROM public.employees e
                JOIN public.employee_company_info c ON c.employee_id=e.id,
                     regexp_split_to_table(COALESCE(c.responsibility_province,''), '[,|;]') value
                WHERE e.is_active=TRUE AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
            ) AS province_values WHERE value<>'' ORDER BY value
            """, [], cancellationToken);
        var productBusinessUnits = await ReadDistinctValuesWithParameters("""
            SELECT DISTINCT BTRIM(product_bu.product_business_unit_name)
            FROM public.employee_product_targets target
            JOIN public.employees e ON e.id=target.employee_id AND e.is_active=TRUE
            JOIN public.product_business_units product_bu
              ON product_bu.id=target.product_business_unit_id AND product_bu.is_active=TRUE
            JOIN public.brands brand ON brand.id=target.brand_id AND brand.is_active=TRUE
            JOIN public.comm_groups comm ON comm.id=target.comm_group_id AND comm.is_active=TRUE
            LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE target.is_current=TRUE
              AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND (cardinality(@brand)=0 OR LOWER(BTRIM(brand.brand_name)) IN (SELECT LOWER(filter_value) FROM unnest(@brand) AS filter_value))
              AND (cardinality(@comm_group)=0 OR LOWER(BTRIM(comm.comm_group_name)) IN (SELECT LOWER(filter_value) FROM unnest(@comm_group) AS filter_value))
            ORDER BY 1
            """,
            [("brand", selectedBrand), ("comm_group", selectedCommGroup)], cancellationToken);
        var brands = await ReadDistinctValuesWithParameters("""
            SELECT DISTINCT BTRIM(brand.brand_name)
            FROM public.employee_product_targets target
            JOIN public.employees e ON e.id=target.employee_id AND e.is_active=TRUE
            JOIN public.product_business_units product_bu
              ON product_bu.id=target.product_business_unit_id AND product_bu.is_active=TRUE
            JOIN public.brands brand ON brand.id=target.brand_id AND brand.is_active=TRUE
            JOIN public.comm_groups comm ON comm.id=target.comm_group_id AND comm.is_active=TRUE
            LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE target.is_current=TRUE
              AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND (cardinality(@product_bu)=0 OR LOWER(BTRIM(product_bu.product_business_unit_name)) IN (SELECT LOWER(filter_value) FROM unnest(@product_bu) AS filter_value))
              AND (cardinality(@comm_group)=0 OR LOWER(BTRIM(comm.comm_group_name)) IN (SELECT LOWER(filter_value) FROM unnest(@comm_group) AS filter_value))
            ORDER BY 1
            """,
            [("product_bu", selectedProductBusinessUnit), ("comm_group", selectedCommGroup)], cancellationToken);
        var commGroups = await ReadDistinctValuesWithParameters("""
            SELECT DISTINCT BTRIM(comm.comm_group_name)
            FROM public.employee_product_targets target
            JOIN public.employees e ON e.id=target.employee_id AND e.is_active=TRUE
            JOIN public.product_business_units product_bu
              ON product_bu.id=target.product_business_unit_id AND product_bu.is_active=TRUE
            JOIN public.brands brand ON brand.id=target.brand_id AND brand.is_active=TRUE
            JOIN public.comm_groups comm ON comm.id=target.comm_group_id AND comm.is_active=TRUE
            LEFT JOIN public.employee_company_info c ON c.employee_id=e.id
            WHERE target.is_current=TRUE
              AND COALESCE(BTRIM(c.employee_status),'')<>'ลาออก'
              AND (cardinality(@product_bu)=0 OR LOWER(BTRIM(product_bu.product_business_unit_name)) IN (SELECT LOWER(filter_value) FROM unnest(@product_bu) AS filter_value))
              AND (cardinality(@brand)=0 OR LOWER(BTRIM(brand.brand_name)) IN (SELECT LOWER(filter_value) FROM unnest(@brand) AS filter_value))
            ORDER BY 1
            """,
            [("product_bu", selectedProductBusinessUnit), ("brand", selectedBrand)], cancellationToken);
        return Ok(new EmployeeListFilterOptions(
            businessUnits, departments, positions, provinces,
            productBusinessUnits, brands, commGroups) { Companies = companies });
    }

    [HttpGet("resigned")]
    public async Task<ActionResult<IReadOnlyList<Employee>>> GetResigned(
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(authenticatedEmployeeId) ||
            !await pageAccessService.HasAccess(
                authenticatedEmployeeId, "EMPLOYEES_RESIGNED", cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                "ไม่มีสิทธิ์ดูข้อมูลพนักงานที่ลาออก");
        }

        var result = new List<Employee>();
        await using var command = dataSource.CreateCommand($$"""
            SELECT resigned.*, (
                SELECT substring(history.details_text FROM 'ลาออก ([0-9]{4}-[0-9]{2}-[0-9]{2})$')
                FROM public.employee_activity_history history
                WHERE history.employee_id = resigned.id
                  AND history.action_key = 'DATA_IMPORT'
                  AND history.action_by IN ('LOTUS_RESIGNED_HISTORY', 'LOTUS_EMPLOYEE_IMPORT')
                  AND history.details_text ~ 'ลาออก [0-9]{4}-[0-9]{2}-[0-9]{2}$'
                ORDER BY history.action_at DESC, history.id DESC
                LIMIT 1
            ) AS imported_resignation_date
            FROM (
                {{BaseListSelect}}
                WHERE BTRIM(COALESCE(c.employee_status, '')) = 'ลาออก'
            ) resigned
            ORDER BY resigned.employee_code
            """);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var importedDateOrdinal = reader.GetOrdinal("imported_resignation_date");
        while (await reader.ReadAsync(cancellationToken))
        {
            var employee = ReadBaseEmployee(reader);
            employee.ResignationDate = employee.LastWorkingDate;
            if (employee.ResignationDate is null && !reader.IsDBNull(importedDateOrdinal) &&
                DateOnly.TryParseExact(reader.GetString(importedDateOrdinal), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var importedDate))
                employee.ResignationDate = importedDate;
            result.Add(RedactToBasic(employee));
        }
        return Ok(result);
    }

    [HttpGet("{id:int}")]
    public async Task<ActionResult<Employee>> GetById(int id, CancellationToken cancellationToken)
    {
        var employee = await FindById(id, cancellationToken);
        if (employee is null)
            return NotFound();

        if (string.Equals(employee.EmployeeStatus, EmployeeStatusValues.Resigned,
                StringComparison.Ordinal))
        {
            var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
            if (string.IsNullOrWhiteSpace(authenticatedEmployeeId) ||
                !await pageAccessService.HasAccess(
                    authenticatedEmployeeId, "EMPLOYEES_RESIGNED", cancellationToken))
            {
                return StatusCode(StatusCodes.Status403Forbidden,
                    "ไม่มีสิทธิ์ดูข้อมูลพนักงานที่ลาออก");
            }
        }

        var viewerEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        var isOwner = string.Equals(
            viewerEmployeeId, employee.EmployeeCode, StringComparison.OrdinalIgnoreCase);
        async Task<bool> Has(string action) =>
            !string.IsNullOrWhiteSpace(viewerEmployeeId) &&
            await actionPermissionService.HasPermission(
                viewerEmployeeId, "EMPLOYEES", action, cancellationToken);

        var canViewPersonal = isOwner || await Has("VIEW_PERSONAL") || await Has("EDIT_PERSONAL");
        var canViewCompany = isOwner || await Has("VIEW_COMPANY") || await Has("EDIT_INTERNAL");
        var canViewBasicCurrentAddress = await Has("VIEW_BASIC_CURRENT_ADDRESS");
        var canViewAccounting = await Has("VIEW_ACCOUNTING") || await Has("EDIT_ACCOUNTING");
        var canViewWork = isOwner || await Has("VIEW_WORK_HISTORY") || await Has("EDIT_WORK_HISTORY");
        var canViewEducation = isOwner || await Has("VIEW_EDUCATION") || await Has("EDIT_EDUCATION");
        var canViewTraining = isOwner || await Has("VIEW_TRAINING") || await Has("EDIT_TRAINING");
        var canViewTax = isOwner || await Has("VIEW_TAX_DEDUCTION") || await Has("EDIT_TAX_DEDUCTION");
        if (canViewCompany)
            employee.CurrentWorkScheduleDisplay = await LoadCurrentWorkScheduleDisplay(id, cancellationToken);

        return Ok(RedactForViewer(employee, canViewPersonal, canViewCompany,
            canViewAccounting, canViewWork, canViewEducation, canViewTraining, canViewTax,
            canViewBasicCurrentAddress));
    }

    private static Employee RedactForViewer(
        Employee employee,
        bool canViewPersonal,
        bool canViewCompany,
        bool canViewAccounting = false,
        bool canViewWork = false,
        bool canViewEducation = false,
        bool canViewTraining = false,
        bool canViewTax = false,
        bool canViewBasicCurrentAddress = false)
    {
        if (!canViewPersonal) RedactPersonalData(employee);
        if (!canViewPersonal && !canViewBasicCurrentAddress)
        {
            employee.CurrentAddress = string.Empty;
            employee.ResidenceSubdistrict = string.Empty;
            employee.ResidenceDistrict = string.Empty;
            employee.ResidencePostalCode = string.Empty;
        }
        if (!canViewCompany) RedactCompanyData(employee);
        if (!canViewAccounting) RedactAccountingData(employee);
        if (!canViewWork) RedactWorkData(employee);
        if (!canViewEducation) RedactEducationData(employee);
        if (!canViewTraining) RedactTrainingData(employee);
        if (!canViewTax) RedactTaxData(employee);
        return employee;
    }

    private static Employee RedactToBasic(Employee employee)
    {
        // The employee profile shows contact and reporting details.
        employee.Email2 = string.Empty;
        employee.ReportingToAssignments.Clear();
        return RedactForViewer(employee, false, false);
    }

    private static void RedactPersonalData(Employee employee)
    {
        employee.HomePhone = string.Empty;
        employee.MacAddress = string.Empty;
        employee.NationalId = string.Empty;
        employee.BirthDate = null;
        employee.Gender = string.Empty;
        employee.Religion = string.Empty;
        employee.BloodType = string.Empty;
        employee.IdCardAddress = string.Empty;
        employee.IdCardProvince = string.Empty;
        employee.IdCardDistrict = string.Empty;
        employee.IdCardSubdistrict = string.Empty;
        employee.IdCardPostalCode = string.Empty;
        employee.IdCardSameAsCurrent = false;
        employee.HouseRegistrationAddress = string.Empty;
        employee.HouseRegistrationProvince = string.Empty;
        employee.HouseRegistrationDistrict = string.Empty;
        employee.HouseRegistrationSubdistrict = string.Empty;
        employee.HouseRegistrationPostalCode = string.Empty;
        employee.HouseRegistrationSameAsCurrent = false;
        employee.HouseRegistrationSameAsIdCard = false;
        employee.EmergencyContactName = string.Empty;
        employee.EmergencyContactPhone = string.Empty;
        employee.EmergencyContactAddress = string.Empty;
        employee.EmergencyContactProvince = string.Empty;
        employee.EmergencyContactDistrict = string.Empty;
        employee.EmergencyContactSubdistrict = string.Empty;
        employee.EmergencyContactPostalCode = string.Empty;
        employee.CurrentAddressMapUrl = string.Empty;
    }

    private static void RedactCompanyData(Employee employee)
    {
        employee.ReportingToAssignments = employee.ReportingToAssignments
            .Where(assignment => assignment.ReportingTypeCode != "LEAVE_APPROVE")
            .Select(assignment => new EmployeeReportingTo
            {
                ReportingTypeCode = assignment.ReportingTypeCode,
                ReportingTypeName = assignment.ReportingTypeName,
                ApproverName = assignment.ApproverName
            })
            .ToList();
        employee.LotusNotesEmail = string.Empty;
        employee.Company = string.Empty;
        employee.Division = string.Empty;
        employee.Section = string.Empty;
        employee.EmploymentType = string.Empty;
        employee.WorkLocation = string.Empty;
        if (employee.EmployeeStatus != EmployeeStatusValues.Resigned)
            employee.EmployeeStatus = string.Empty;
        employee.BuddyName = string.Empty;
        employee.BuddyEmployeeId = null;
        employee.DirectPhone = string.Empty;
        employee.ProductsResponsible = string.Empty;
        employee.FunctionalSupervisorName = string.Empty;
        employee.WorkSchedule = string.Empty;
        employee.CurrentWorkScheduleDisplay = null;
        employee.JobCode = string.Empty;
        employee.BranchCode = string.Empty;
        employee.AppointmentDate = null;
        employee.ProvidentFundStartDate = null;
        employee.WorkExperienceType = string.Empty;
        employee.HasCompanyParking = null;
        employee.CanTravelUpcountry = null;
        employee.ExcludeAttendanceCalculation = false;
    }

    private static void RedactAccountingData(Employee employee)
    {
        employee.BankName = string.Empty;
        employee.BankBranch = string.Empty;
        employee.BankAccountName = string.Empty;
        employee.BankAccountNumber = string.Empty;
        employee.BankAccountType = string.Empty;
        employee.PromptPayId = string.Empty;
        employee.SocialSecurityNumber = string.Empty;
        employee.TaxpayerIdentificationNumber = string.Empty;
        employee.SalaryAccountNumber = string.Empty;
        employee.SavingsLotteryNumber = null;
    }

    private static void RedactWorkData(Employee employee)
    {
        employee.PreviousCompany = string.Empty;
        employee.PreviousPosition = string.Empty;
        employee.PreviousWorkPeriod = string.Empty;
        employee.PreviousWorkDetails = string.Empty;
        employee.WorkHistory = [];
    }

    private static void RedactEducationData(Employee employee)
    {
        employee.EducationLevel = string.Empty;
        employee.EducationInstitution = string.Empty;
        employee.EducationMajor = string.Empty;
        employee.EducationGraduationYear = string.Empty;
        employee.EducationHistory = [];
    }

    private static void RedactTrainingData(Employee employee)
    {
        employee.TrainingCourse = string.Empty;
        employee.TrainingOrganizer = string.Empty;
        employee.TrainingDate = null;
        employee.TrainingDetails = string.Empty;
        employee.TrainingHistory = [];
    }

    private static void RedactTaxData(Employee employee)
    {
        employee.FamilyMemberName = string.Empty;
        employee.FamilyRelationship = string.Empty;
        employee.FamilyPhone = string.Empty;
        employee.FamilyOccupation = string.Empty;
        employee.MaritalStatus = string.Empty;
        employee.IsMarriageRegistered = null;
        employee.SpouseTitle = string.Empty;
        employee.SpouseName = string.Empty;
        employee.MarriageDate = null;
        employee.SpouseHasIncome = null;
        employee.SpouseNationalId = string.Empty;
        employee.SpousePassportId = string.Empty;
        employee.SpousePassportName = string.Empty;
        employee.SpousePassportFileName = string.Empty;
        employee.UneducatedChildCount = 0;
        employee.StudyingChildCount = 0;
        employee.LifeInsuranceAmount = 0;
        employee.ParentSupportDeductionAmount = 0;
        employee.SpouseParentSupportDeductionAmount = 0;
    }

    [HttpGet("{id:int}/personal-documents")]
    public async Task<ActionResult<IReadOnlyList<EmployeePersonalDocumentDto>>> GetPersonalDocuments(
        int id,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await CanViewPersonalDocuments(authenticatedEmployeeId, cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ดูเอกสารส่วนตัว");

        const string sql = """
            SELECT d.id, d.employee_id, d.original_file_name, d.content_type,
                   d.file_size_bytes, d.uploaded_by, d.uploaded_by_name, d.uploaded_at
            FROM public.employee_personal_documents d
            WHERE d.employee_id = @employee_id
              AND d.is_active = TRUE
            ORDER BY d.uploaded_at DESC, d.id DESC
            """;
        var result = new List<EmployeePersonalDocumentDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new EmployeePersonalDocumentDto(
                reader.GetInt64(0),
                checked((int)reader.GetInt64(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetInt64(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetFieldValue<DateTimeOffset>(7)));
        }
        return Ok(result);
    }

    [HttpGet("{id:int}/recruit-document-links")]
    public async Task<ActionResult<IReadOnlyList<EmployeeRecruitDocumentLinkDto>>> GetRecruitDocumentLinks(
        int id,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await HasEmployeeAction(authenticatedEmployeeId, "VIEW_RECRUIT_DOCUMENTS", cancellationToken) &&
            !await HasEmployeeAction(authenticatedEmployeeId, "MANAGE_RECRUIT_DOCUMENTS", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ดูเอกสาร Recruit");

        const string sql = """
            SELECT id, employee_id, link_url, added_by, added_by_name, added_at
            FROM public.employee_recruit_document_links
            WHERE employee_id = @employee_id
              AND is_active = TRUE
            ORDER BY added_at DESC, id DESC
            """;
        var result = new List<EmployeeRecruitDocumentLinkDto>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new EmployeeRecruitDocumentLinkDto(
                reader.GetInt64(0),
                checked((int)reader.GetInt64(1)),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5)));
        }
        return Ok(result);
    }

    [HttpPost("{id:int}/recruit-document-links")]
    public async Task<ActionResult<IReadOnlyList<EmployeeRecruitDocumentLinkDto>>> AddRecruitDocumentLink(
        int id,
        AddEmployeeRecruitDocumentLinkRequest request,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await HasEmployeeAction(authenticatedEmployeeId, "MANAGE_RECRUIT_DOCUMENTS", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์เพิ่มเอกสาร Recruit");

        var linkUrl = request.Url?.Trim() ?? string.Empty;
        if (!RecruitDocumentUrl.IsValid(linkUrl))
        {
            return BadRequest($"กรุณาระบุลิงก์แบบเต็มที่ขึ้นต้นด้วย {RecruitDocumentUrl.SupportedFormats}");
        }

        var actorName = await ResolveEmployeeName(authenticatedEmployeeId!, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        const string insertSql = """
            INSERT INTO public.employee_recruit_document_links
                (employee_id, link_url, added_by, added_by_name)
            VALUES
                (@employee_id, @link_url, @added_by, @added_by_name)
            RETURNING id
            """;
        long linkId;
        try
        {
            await using var command = new NpgsqlCommand(insertSql, connection, transaction);
            command.Parameters.AddWithValue("employee_id", id);
            command.Parameters.AddWithValue("link_url", linkUrl);
            command.Parameters.AddWithValue("added_by", authenticatedEmployeeId!);
            command.Parameters.AddWithValue("added_by_name", actorName);
            linkId = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken);
            return Conflict("ลิงก์เอกสาร Recruit นี้มีอยู่แล้ว");
        }

        await InsertEmployeeActivityHistory(
            connection, transaction, id, "RECRUIT_DOCUMENT_LINK_ADDED",
            $"เพิ่มลิงก์เอกสาร Recruit: {linkUrl}",
            "RECRUIT_DOCUMENT_LINK", linkId, authenticatedEmployeeId!, actorName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetRecruitDocumentLinks(id, cancellationToken);
    }

    [HttpDelete("{id:int}/recruit-document-links/{linkId:long}")]
    public async Task<IActionResult> DeleteRecruitDocumentLink(
        int id,
        long linkId,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await HasEmployeeAction(authenticatedEmployeeId, "MANAGE_RECRUIT_DOCUMENTS", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ลบเอกสาร Recruit");

        var actorName = await ResolveEmployeeName(authenticatedEmployeeId!, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        const string sql = """
            UPDATE public.employee_recruit_document_links
            SET is_active = FALSE,
                deleted_by = @deleted_by,
                deleted_by_name = @deleted_by_name,
                deleted_at = CURRENT_TIMESTAMP
            WHERE id = @link_id
              AND employee_id = @employee_id
              AND is_active = TRUE
            RETURNING link_url
            """;
        string? linkUrl;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("link_id", linkId);
            command.Parameters.AddWithValue("employee_id", id);
            command.Parameters.AddWithValue("deleted_by", authenticatedEmployeeId!);
            command.Parameters.AddWithValue("deleted_by_name", actorName);
            linkUrl = (string?)await command.ExecuteScalarAsync(cancellationToken);
        }
        if (linkUrl is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            return NotFound("ไม่พบลิงก์เอกสาร Recruit หรือถูกลบไปแล้ว");
        }

        await InsertEmployeeActivityHistory(
            connection, transaction, id, "RECRUIT_DOCUMENT_LINK_DELETED",
            $"ลบลิงก์เอกสาร Recruit: {linkUrl}",
            "RECRUIT_DOCUMENT_LINK", linkId, authenticatedEmployeeId!, actorName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("{id:int}/change-history")]
    public async Task<ActionResult<IReadOnlyList<EmployeeChangeHistoryDto>>> GetChangeHistory(
        int id,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await HasEmployeeAction(authenticatedEmployeeId, "VIEW_CHANGE_HISTORY", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ดูประวัติการเปลี่ยนแปลงข้อมูลพนักงาน");

        var canViewAccounting = await HasEmployeeAction(authenticatedEmployeeId, "VIEW_ACCOUNTING", cancellationToken) ||
            await HasEmployeeAction(authenticatedEmployeeId, "EDIT_ACCOUNTING", cancellationToken);

        const string sql = """
            SELECT request.id, request.request_no, request.status, request.request_reason,
                   request.requested_by, request.requested_by_name, request.requested_at,
                   request.reviewed_by, request.reviewed_by_name, request.reviewed_at,
                   request.review_remark, request.changes_json::text,
                   history.id, history.action, history.details_text,
                   history.action_by, history.action_by_name, history.action_at
            FROM public.employees employee
            JOIN public.employee_edit_requests request
              ON request.employee_id = employee.employee_code
            LEFT JOIN public.employee_edit_request_history history
              ON history.employee_edit_request_id = request.id
            WHERE employee.id = @employee_id
            ORDER BY request.requested_at DESC, request.id DESC,
                     history.action_at, history.id
            """;
        var requests = new List<EmployeeChangeHistoryBuilder>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var requestId = reader.GetInt64(0);
            var item = requests.LastOrDefault(value => value.RequestId == requestId);
            if (item is null)
            {
                var changes = ReadFieldChanges(reader.GetString(11));
                item = new EmployeeChangeHistoryBuilder(
                    requestId,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetFieldValue<DateTimeOffset>(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetFieldValue<DateTimeOffset>(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    changes);
                requests.Add(item);
            }

            if (!reader.IsDBNull(12))
            {
                item.Actions.Add(new EmployeeChangeHistoryActionDto(
                    reader.GetInt64(12),
                    reader.GetString(13),
                    reader.GetString(14),
                    reader.GetString(15),
                    reader.GetString(16),
                    reader.GetFieldValue<DateTimeOffset>(17)));
            }
        }

        var result = requests.Select(item => item.ToDto()).ToList();
        const string activitySql = """
            SELECT id, action_key, details_text, action_by, action_by_name, action_at,
                   changes_json::text
            FROM public.employee_activity_history
            WHERE employee_id = @employee_id
            ORDER BY action_at DESC, id DESC
            """;
        await using (var activityCommand = dataSource.CreateCommand(activitySql))
        {
            activityCommand.Parameters.AddWithValue("employee_id", id);
            await using var activityReader = await activityCommand.ExecuteReaderAsync(cancellationToken);
            while (await activityReader.ReadAsync(cancellationToken))
            {
                var historyId = activityReader.GetInt64(0);
                var action = activityReader.GetString(1);
                var details = activityReader.GetString(2);
                var actionBy = activityReader.GetString(3);
                var actionByName = activityReader.GetString(4);
                var actionAt = activityReader.GetFieldValue<DateTimeOffset>(5);
                var changes = ReadFieldChanges(activityReader.GetString(6));
                if (!canViewAccounting)
                    changes = changes.Where(change => change.FieldKey != "accounting.savingsLotteryNumber").ToList();
                result.Add(new EmployeeChangeHistoryDto(
                    -historyId,
                    action switch
                    {
                        "PERSONAL_DOCUMENT_ADDED" => "เพิ่มเอกสารส่วนตัว",
                        "PERSONAL_DOCUMENT_DELETED" => "ลบเอกสารส่วนตัว",
                        "RECRUIT_DOCUMENT_LINK_ADDED" => "เพิ่มลิงก์เอกสาร Recruit",
                        "RECRUIT_DOCUMENT_LINK_DELETED" => "ลบลิงก์เอกสาร Recruit",
                        "EMPLOYEE_PERSONAL_UPDATED" => "แก้ไขข้อมูลส่วนบุคคล",
                        "EMPLOYEE_INTERNAL_UPDATED" => "แก้ไขข้อมูลภายในบริษัท",
                        "EMPLOYEE_ACCOUNTING_UPDATED" => "แก้ไขข้อมูลทางบัญชี",
                        "EMPLOYEE_WORK_UPDATED" => "แก้ไขประวัติการทำงาน",
                        "EMPLOYEE_TRAINING_UPDATED" => "แก้ไขประวัติการอบรม & สัมมนา",
                        _ => "ปรับปรุงเอกสารพนักงาน"
                    },
                    "COMPLETED",
                    details,
                    actionBy,
                    actionByName,
                    actionAt,
                    null, null, null, null,
                    changes,
                    [new EmployeeChangeHistoryActionDto(
                        historyId, action, details, actionBy, actionByName, actionAt)])
                { HistoryType = "ACTIVITY" });
            }
        }

        return Ok(result.OrderByDescending(item => item.RequestedAt).ThenByDescending(item => item.RequestId));
    }

    [HttpPost("{id:int}/personal-documents")]
    public async Task<ActionResult<IReadOnlyList<EmployeePersonalDocumentDto>>> AddPersonalDocuments(
        int id,
        AddEmployeePersonalDocumentsRequest request,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await CanManagePersonalDocuments(authenticatedEmployeeId, cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์เพิ่มเอกสารส่วนตัว");

        var validationError = ValidatePersonalDocuments(request.Attachments);
        if (validationError is not null)
            return BadRequest(validationError);

        var actorName = await ResolveEmployeeName(authenticatedEmployeeId!, cancellationToken);
        const string insertSql = """
            INSERT INTO public.employee_personal_documents
                (employee_id, original_file_name, content_type, file_size_bytes,
                 file_content, uploaded_by, uploaded_by_name)
            VALUES
                (@employee_id, @file_name, @content_type, @file_size,
                 @file_content, @uploaded_by, @uploaded_by_name)
            RETURNING id
            """;
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        foreach (var attachment in request.Attachments)
        {
            await using var command = new NpgsqlCommand(insertSql, connection, transaction);
            command.Parameters.AddWithValue("employee_id", id);
            command.Parameters.AddWithValue("file_name", Path.GetFileName(attachment.FileName));
            command.Parameters.AddWithValue("content_type", NormalizePersonalDocumentContentType(attachment));
            command.Parameters.AddWithValue("file_size", (long)attachment.Content.Length);
            command.Parameters.Add("file_content", NpgsqlDbType.Bytea).Value = attachment.Content;
            command.Parameters.AddWithValue("uploaded_by", authenticatedEmployeeId!);
            command.Parameters.AddWithValue("uploaded_by_name", actorName);
            var documentId = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
            await InsertEmployeeActivityHistory(
                connection, transaction, id, "PERSONAL_DOCUMENT_ADDED",
                $"เพิ่มเอกสาร {Path.GetFileName(attachment.FileName)} ขนาด {attachment.Content.LongLength} ไบต์",
                "PERSONAL_DOCUMENT", documentId, authenticatedEmployeeId!, actorName, cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
        return await GetPersonalDocuments(id, cancellationToken);
    }

    [HttpDelete("{id:int}/personal-documents/{documentId:long}")]
    public async Task<IActionResult> DeletePersonalDocument(
        int id,
        long documentId,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await CanManagePersonalDocuments(authenticatedEmployeeId, cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ลบเอกสารส่วนตัว");

        var actorName = await ResolveEmployeeName(authenticatedEmployeeId!, cancellationToken);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        const string sql = """
            UPDATE public.employee_personal_documents
            SET is_active = FALSE,
                deleted_by = @deleted_by,
                deleted_by_name = @deleted_by_name,
                deleted_at = CURRENT_TIMESTAMP
            WHERE id = @document_id
              AND employee_id = @employee_id
              AND is_active = TRUE
            RETURNING original_file_name, file_size_bytes
            """;
        string? fileName = null;
        long fileSize = 0;
        await using (var command = new NpgsqlCommand(sql, connection, transaction))
        {
            command.Parameters.AddWithValue("document_id", documentId);
            command.Parameters.AddWithValue("employee_id", id);
            command.Parameters.AddWithValue("deleted_by", authenticatedEmployeeId!);
            command.Parameters.AddWithValue("deleted_by_name", actorName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                fileName = reader.GetString(0);
                fileSize = reader.GetInt64(1);
            }
        }

        if (fileName is null)
            return NotFound("ไม่พบเอกสารส่วนตัว หรือเอกสารถูกลบไปแล้ว");

        await InsertEmployeeActivityHistory(
            connection, transaction, id, "PERSONAL_DOCUMENT_DELETED",
            $"ลบเอกสาร {fileName} ขนาด {fileSize} ไบต์",
            "PERSONAL_DOCUMENT", documentId, authenticatedEmployeeId!, actorName, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return NoContent();
    }

    [HttpGet("{id:int}/personal-documents/{documentId:long}/preview")]
    public async Task<IActionResult> PreviewPersonalDocument(
        int id,
        long documentId,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (!await CanViewPersonalDocuments(authenticatedEmployeeId, cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ดูเอกสารส่วนตัว");

        const string sql = """
            SELECT original_file_name, content_type, file_content
            FROM public.employee_personal_documents
            WHERE id = @document_id
              AND employee_id = @employee_id
              AND is_active = TRUE
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("document_id", documentId);
        command.Parameters.AddWithValue("employee_id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return NotFound("ไม่พบเอกสารส่วนตัว");

        var fileName = reader.GetString(0);
        var contentType = reader.GetString(1);
        var content = reader.GetFieldValue<byte[]>(2);
        Response.Headers.ContentDisposition =
            $"inline; filename*=UTF-8''{Uri.EscapeDataString(fileName)}";
        return File(content, contentType);
    }

    [HttpPost]
    public async Task<ActionResult<Employee>> Create(Employee employee, CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(authenticatedEmployeeId))
            return Unauthorized();
        if (!await pageAccessService.HasAccess(authenticatedEmployeeId, "EMPLOYEES", cancellationToken) ||
            !await actionPermissionService.HasPermission(
                authenticatedEmployeeId, "EMPLOYEES", "CREATE", cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์เพิ่มพนักงาน");
        }

        employee.EmployeeCode = EmployeeCodeFormat.NormalizeNew(employee.EmployeeCode);
        employee.EmployeeStatus = EmployeeStatusValues.Normalize(employee.EmployeeStatus);
        employee.SavingsLotteryNumber = employee.SavingsLotteryNumber?.Trim();
        if (employee.SavingsLotteryNumber?.Length > 50)
            return BadRequest("เลขสลากออมสินต้องไม่เกิน 50 ตัวอักษร");
        if (!EmployeeCodeFormat.IsValid(employee.EmployeeCode))
            return BadRequest("รหัสพนักงานต้องเป็นตัวเลข 6 หลัก เช่น 004193");

        if (string.Equals(employee.EmployeeCode, employee.SupervisorEmployeeId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(employee.EmployeeCode, employee.LeaveApproverEmployeeId, StringComparison.OrdinalIgnoreCase))
            return BadRequest("ไม่สามารถเลือกพนักงานคนเดียวกันเป็นหัวหน้าหรือผู้อนุมัติลาของตนเองได้");

        if (string.IsNullOrWhiteSpace(employee.EmployeeCode) ||
            string.IsNullOrWhiteSpace(employee.FirstName) ||
            string.IsNullOrWhiteSpace(employee.LastName) ||
            string.IsNullOrWhiteSpace(employee.Department) ||
            string.IsNullOrWhiteSpace(employee.Position))
            return BadRequest("กรุณากรอกรหัสพนักงาน ชื่อ นามสกุล แผนก และตำแหน่งให้ครบถ้วน");

        if (!IsValidProfileImage(employee.ProfileImageDataUrl))
            return BadRequest("รูปโปรไฟล์ไม่ถูกต้องหรือมีขนาดใหญ่เกิน 2 MB");

        if (!await WorkScheduleValueValidator.IsKnownAsync(
                dataSource, employee.WorkSchedule, cancellationToken))
            return BadRequest(WorkScheduleValueValidator.InvalidMessage);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            employee.Id = checked((int)await InsertEmployee(connection, transaction, employee, cancellationToken));
            await UpsertEmployeeTabs(connection, transaction, employee, cancellationToken);
            await ReplaceResponsibilityProvinces(connection, transaction, employee.Id, employee.ResponsibilityProvinces, employee.ResponsibilityProvince, cancellationToken);
            await ReplaceHistories(connection, transaction, employee.Id, employee, cancellationToken);
            var bossNotesEmail = await LotusNotesEmployeeOutbox.FindBossNotesEmailAsync(connection, transaction,
                employee.SupervisorEmployeeId, employee.SupervisorName, cancellationToken);
            var queuedForLotusNotes = await LotusNotesEmployeeOutbox.QueueAsync(
                connection, transaction, configuration, "EMPLOYEE_CREATED", null, employee.Id,
                employee.EmployeeCode, employee.FullName, employee.NationalId,
                LotusNotesEmployeePayloadBuilder.Build(employee, bossNotesEmail), cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (queuedForLotusNotes) lotusNotesOutboxSignal.Notify();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken);
            return Conflict("รหัสพนักงานหรืออีเมลนี้มีอยู่ในระบบแล้ว");
        }
        catch (PostgresException exception) when (
            exception.SqlState == "22023" &&
            exception.MessageText.StartsWith("Unknown work schedule", StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(cancellationToken);
            return BadRequest(WorkScheduleValueValidator.InvalidMessage);
        }
        return CreatedAtAction(nameof(GetById), new { id = employee.Id },
            await FindById(employee.Id, cancellationToken));
    }

    [HttpPost("export")]
    public async Task<ActionResult> ExportEmployees(
        EmployeeExportSelectionRequest request,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(authenticatedEmployeeId))
            return Unauthorized();
        var exportAction = request.BasicOnly ? "EXPORT_BASIC" : "EXPORT";
        if (!await pageAccessService.HasAccess(authenticatedEmployeeId, "EMPLOYEES", cancellationToken) ||
            !await actionPermissionService.HasPermission(
                authenticatedEmployeeId, "EMPLOYEES", exportAction, cancellationToken))
        {
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์ Export ข้อมูลพนักงาน");
        }

        var employeeIds = request.EmployeeIds.Distinct().ToList();
        if (employeeIds.Count == 0)
            return BadRequest("ไม่พบพนักงานที่ต้องการ Export");
        if (employeeIds.Count > 5000)
            return BadRequest("Export ได้ไม่เกิน 5,000 คนต่อครั้ง");

        if (request.BasicOnly)
            return Ok(await LoadBasicExportRows(employeeIds, cancellationToken));

        return Ok(await LoadFullExportRows(employeeIds, request.IncludeProfileImages, cancellationToken));
    }

    private async Task<IReadOnlyList<Employee>> LoadFullExportRows(
        IReadOnlyList<int> employeeIds, bool includeProfileImages, CancellationToken cancellationToken)
    {
        var employeesById = new Dictionary<long, Employee>(employeeIds.Count);
        var select = includeProfileImages ? BaseSelect : BaseListSelect;
        await using (var command = dataSource.CreateCommand(select + " WHERE e.id = ANY(@ids)"))
        {
            command.Parameters.AddWithValue("ids", employeeIds.Select(id => (long)id).ToArray());
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var employee = ReadBaseEmployee(reader);
                employeesById.Add(employee.Id, employee);
            }
        }

        if (employeesById.Count == 0) return [];
        await LoadEmployeeDetails(dataSource, employeesById, cancellationToken);
        var employees = employeeIds.Where(id => employeesById.ContainsKey(id))
            .Select(id => employeesById[id]).ToArray();
        var names = await LoadEnglishNamesForExport(employees.SelectMany(employee =>
            employee.ReportingToAssignments.Select(assignment => assignment.ApproverEmployeeCode)
                .Append(employee.SupervisorEmployeeId)
                .Append(employee.LeaveApproverEmployeeId)), cancellationToken);
        foreach (var employee in employees)
        {
            employee.SupervisorName = EnglishNameForExport(
                names, employee.SupervisorEmployeeId, employee.SupervisorName);
            employee.LeaveApproverName = EnglishNameForExport(
                names, employee.LeaveApproverEmployeeId, employee.LeaveApproverName);
            foreach (var assignment in employee.ReportingToAssignments)
            {
                assignment.ApproverName = EnglishNameForExport(
                    names, assignment.ApproverEmployeeCode, assignment.ApproverName);
            }
        }
        return employees;
    }

    private const string EnglishExportName = """
        COALESCE(NULLIF(BTRIM(export_person.full_name_en), ''),
                 BTRIM(CONCAT_WS(' ', NULLIF(BTRIM(export_person.first_name_en), ''),
                                      NULLIF(BTRIM(export_person.last_name_en), ''))))
        """;

    private async Task<IReadOnlyDictionary<string, string>> LoadEnglishNamesForExport(
        IEnumerable<string> employeeCodes, CancellationToken cancellationToken)
    {
        var codes = employeeCodes.Select(code => code.Trim())
            .Where(code => code.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (codes.Length == 0)
            return names;

        const string sql = $"""
            SELECT e.employee_code, {EnglishExportName}
            FROM public.employees e
            JOIN public.employee_basic_info export_person ON export_person.employee_id = e.id
            WHERE e.employee_code = ANY(@codes)
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("codes", codes);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(1);
            if (name.Length > 0) names[reader.GetString(0)] = name;
        }
        return names;
    }

    private static string EnglishNameForExport(
        IReadOnlyDictionary<string, string> names, string employeeCode, string storedName)
    {
        if (names.TryGetValue(employeeCode.Trim(), out var englishName))
            return englishName;

        var legacyName = storedName.Trim();
        return legacyName.Any(char.IsAsciiLetter) &&
               !legacyName.Any(character => character is >= '\u0E00' and <= '\u0E7F')
            ? legacyName
            : string.Empty;
    }

    private async Task<IReadOnlyList<EmployeeBasicExportRow>> LoadBasicExportRows(
        IReadOnlyList<int> employeeIds, CancellationToken cancellationToken)
    {
        const string sql = $"""
            SELECT e.employee_code, b.title,
                   COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                            BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th))),
                   b.full_name_en, b.nickname, c.email2, c.company_mobile, b.personal_mobile,
                   c.internal_extension, c.position_name, c.business_unit, c.department,
                   c.supervisor_name, c.leave_approver_name, {ListResponsibilityProvince},
                   c.branch_name, personal.residence_province, c.start_date,
                   {ListBrands}, {ListCommGroups}, c.checklist_type,
                   COALESCE((
                       SELECT json_agg(json_build_object(
                           'ReportingTypeId', type.id,
                           'ReportingTypeName', type.name_th,
                           'ApproverName', {EnglishExportName})
                           ORDER BY type.display_order, type.id)::text
                       FROM public.system_master_items type
                       LEFT JOIN public.employee_reporting_to relation
                           ON relation.reporting_type_id = type.id AND relation.employee_id = e.id
                       LEFT JOIN public.employee_basic_info export_person ON export_person.employee_id = relation.approver_employee_id
                       WHERE type.category_code = 'REPORTING_TO_TYPE' AND type.is_active = TRUE
                         AND UPPER(type.item_code) <> 'LEAVE_APPROVE'
                   ), '[]'),
                   c.supervisor_employee_id, c.leave_approver_employee_id
            FROM public.employees e
            LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
            LEFT JOIN public.employee_company_info c ON c.employee_id = e.id
            LEFT JOIN public.employee_personal_info personal ON personal.employee_id = e.id
            WHERE e.id = ANY(@employee_ids) AND e.is_active = TRUE
              AND COALESCE(BTRIM(c.employee_status), '') <> 'ลาออก'
            ORDER BY e.employee_code
            """;
        var rows = new List<(EmployeeBasicExportRow Row, string SupervisorCode, string LeaveApproverCode)>(employeeIds.Count);
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_ids", employeeIds.Select(id => (long)id).ToArray());
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = new EmployeeBasicExportRow(
                    EmployeeCodeFormat.Display(S(reader, 0)), S(reader, 1), S(reader, 2), S(reader, 3),
                    S(reader, 4), S(reader, 5), S(reader, 6), S(reader, 7), S(reader, 8), S(reader, 9),
                    S(reader, 10), S(reader, 11), S(reader, 12), S(reader, 13), S(reader, 14), S(reader, 15),
                    S(reader, 16), D(reader, 17), S(reader, 18), S(reader, 19), S(reader, 20),
                    JsonSerializer.Deserialize<List<EmployeeReportingTo>>(reader.GetString(21)) ?? []);
                rows.Add((row, S(reader, 22), S(reader, 23)));
            }
        }

        var names = await LoadEnglishNamesForExport(
            rows.Select(item => item.SupervisorCode).Concat(rows.Select(item => item.LeaveApproverCode)),
            cancellationToken);
        return rows.Select(item => item.Row with
        {
            SupervisorName = EnglishNameForExport(names, item.SupervisorCode, item.Row.SupervisorName),
            LeaveApproverName = EnglishNameForExport(names, item.LeaveApproverCode, item.Row.LeaveApproverName)
        }).ToList();
    }

    [HttpPut("{id:int}/self-service")]
    public async Task<ActionResult<Employee>> UpdateSelfService(
        int id, Employee submitted, CancellationToken cancellationToken)
    {
        return StatusCode(StatusCodes.Status403Forbidden, "ข้อมูลพนักงานต้องแก้ไขผ่านคำขอและรออนุมัติเท่านั้น");

#pragma warning disable CS0162
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        const string basicSql = """
            UPDATE public.employee_basic_info SET
                nickname = @nickname, personal_mobile = @mobile, home_phone = @home_phone
            WHERE employee_id = @id
            """;
        await using (var command = new NpgsqlCommand(basicSql, connection, transaction))
        {
            Add(command, "nickname", submitted.Nickname);
            Add(command, "mobile", submitted.PersonalMobile);
            Add(command, "home_phone", submitted.HomePhone);
            command.Parameters.AddWithValue("id", (long)id);
            if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                return NotFound();
        }

        const string personalSql = """
            UPDATE public.employee_personal_info SET
                current_address = @address,
                emergency_contact_name = @emergency_name,
                emergency_contact_phone = @emergency_phone,
                emergency_contact_address = @emergency_address,
                emergency_contact_province = @emergency_province,
                emergency_contact_district = @emergency_district,
                emergency_contact_subdistrict = @emergency_subdistrict,
                emergency_contact_postal_code = @emergency_postal_code
            WHERE employee_id = @id
            """;
        await using (var command = new NpgsqlCommand(personalSql, connection, transaction))
        {
            Add(command, "address", submitted.CurrentAddress);
            Add(command, "emergency_name", submitted.EmergencyContactName);
            Add(command, "emergency_phone", submitted.EmergencyContactPhone);
            Add(command, "emergency_address", submitted.EmergencyContactAddress);
            Add(command, "emergency_province", submitted.EmergencyContactProvince);
            Add(command, "emergency_district", submitted.EmergencyContactDistrict);
            Add(command, "emergency_subdistrict", submitted.EmergencyContactSubdistrict);
            Add(command, "emergency_postal_code", submitted.EmergencyContactPostalCode);
            command.Parameters.AddWithValue("id", (long)id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        const string familySql = """
            UPDATE public.employee_family_info SET
                family_phone = @phone, current_address_map_url = @map_url
            WHERE employee_id = @id
            """;
        await using (var command = new NpgsqlCommand(familySql, connection, transaction))
        {
            Add(command, "phone", submitted.FamilyPhone);
            Add(command, "map_url", submitted.CurrentAddressMapUrl);
            command.Parameters.AddWithValue("id", (long)id);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await ReplaceTrainingHistory(connection, transaction, id, submitted.TrainingHistory ?? [], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return await GetById(id, cancellationToken);
#pragma warning restore CS0162
    }

    [HttpPut("{id:int}/company")]
    public async Task<ActionResult<Employee>> UpdateCompany(
        int id,
        [FromQuery] string actorEmployeeId,
        Employee submitted,
        CancellationToken cancellationToken)
    {
        var authenticatedEmployeeId = await ResolveAuthenticatedEmployeeId(cancellationToken);
        if (string.IsNullOrWhiteSpace(authenticatedEmployeeId) ||
            string.IsNullOrWhiteSpace(actorEmployeeId) ||
            !string.Equals(authenticatedEmployeeId, actorEmployeeId.Trim(), StringComparison.OrdinalIgnoreCase))
            return StatusCode(StatusCodes.Status403Forbidden, "บัญชีผู้ใช้งานไม่ตรงกับผู้แก้ไขข้อมูล");

        if (!await actionPermissionService.HasPermission(
                authenticatedEmployeeId, "EMPLOYEES", "EDIT_INTERNAL", cancellationToken))
            return StatusCode(StatusCodes.Status403Forbidden, "ไม่มีสิทธิ์แก้ไขข้อมูลพนักงานโดยตรง");

        var existing = await FindById(id, cancellationToken);
        if (existing is null)
            return NotFound();
        if (!await WorkScheduleValueValidator.IsKnownAsync(
                dataSource, submitted.WorkSchedule, cancellationToken))
            return BadRequest(WorkScheduleValueValidator.InvalidMessage);
        var isResigning = EmployeeStatusValues.Normalize(submitted.EmployeeStatus) == EmployeeStatusValues.Resigned;
        if (isResigning && (submitted.LastWorkingDate is not { } lastWorkingDate || lastWorkingDate == default))
            return BadRequest("กรุณาระบุวันสุดท้ายที่ปฏิบัตงาน");
        if (!isResigning)
            submitted.LastWorkingDate = null;
        var activityChanges = BuildDirectChanges("internal", existing, submitted);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        try
        {
            const string basicSql = """
                UPDATE public.employee_basic_info
                SET email_alias = @lotus_email,
                    email_address = @email
                WHERE employee_id = @id
                """;
            await using (var command = new NpgsqlCommand(basicSql, connection, transaction))
            {
                command.Parameters.AddWithValue("id", (long)id);
                Add(command, "lotus_email", submitted.LotusNotesEmail);
                Add(command, "email", submitted.Email);
                if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                    return NotFound();
            }

            const string companySql = """
                UPDATE public.employee_company_info SET
                    email2 = @email2,
                    company_name = @company, business_unit = @bu,
                    department = @department, position_name = @position,
                    supervisor_name = @supervisor,
                    supervisor_employee_id = @supervisor_employee_id,
                    leave_approver_name = @approver,
                    leave_approver_employee_id = @leave_approver_employee_id,
                    buddy_name = @buddy,
                    buddy_employee_id = CASE
                        WHEN @buddy_selected THEN @buddy_employee_id
                        WHEN buddy_name IS DISTINCT FROM @buddy THEN NULL
                        ELSE buddy_employee_id END,
                    employment_type = @employment_type,
                    work_schedule = @schedule,
                    employee_status = @status,
                    last_working_date = @last_working_date,
                    internal_extension = @extension, direct_phone = @direct,
                    company_mobile = @company_mobile,
                    branch_name = @branch_name,
                    responsibility_province = @province, checklist_type = @checklist,
                    products_responsible = @products, start_date = @start,
                    work_experience_type = @experience,
                    has_company_parking = @parking,
                    can_travel_upcountry = @travel,
                    exclude_attendance_calculation = @exclude_attendance
                WHERE employee_id = @id
                """;
            await using (var command = new NpgsqlCommand(companySql, connection, transaction))
            {
                command.Parameters.AddWithValue("id", (long)id);
                Add(command, "email2", submitted.Email2);
                Add(command, "company", submitted.Company); Add(command, "bu", submitted.BusinessUnit);
                Add(command, "department", submitted.Department); Add(command, "position", submitted.Position);
                Add(command, "supervisor", submitted.SupervisorName);
                Add(command, "supervisor_employee_id", submitted.SupervisorEmployeeId);
                Add(command, "approver", submitted.LeaveApproverName);
                Add(command, "leave_approver_employee_id", submitted.LeaveApproverEmployeeId);
                Add(command, "buddy", submitted.BuddyName);
                Add(command, "buddy_employee_id", submitted.BuddyEmployeeId);
                command.Parameters.AddWithValue("buddy_selected", submitted.BuddyEmployeeId is not null);
                Add(command, "employment_type", submitted.EmploymentType);
                Add(command, "schedule", submitted.WorkSchedule);
                Add(command, "status", submitted.EmployeeStatus); Add(command, "extension", submitted.InternalExtension);
                AddDate(command, "last_working_date", submitted.LastWorkingDate);
                Add(command, "direct", submitted.DirectPhone); Add(command, "company_mobile", submitted.CompanyMobile);
                Add(command, "branch_name", submitted.BranchName); Add(command, "province", JoinResponsibilityProvinces(submitted.ResponsibilityProvinces, submitted.ResponsibilityProvince));
                Add(command, "checklist", submitted.ChecklistType); Add(command, "products", submitted.ProductsResponsible);
                AddDate(command, "start", submitted.StartDate == default ? null : submitted.StartDate);
                Add(command, "experience", submitted.WorkExperienceType); AddBoolean(command, "parking", submitted.HasCompanyParking);
                AddBoolean(command, "travel", submitted.CanTravelUpcountry);
                command.Parameters.AddWithValue("exclude_attendance", submitted.ExcludeAttendanceCalculation);
                if (await command.ExecuteNonQueryAsync(cancellationToken) == 0)
                    return NotFound();
            }

            if (!string.Equals(existing.ResidenceProvince?.Trim(), submitted.ResidenceProvince?.Trim(), StringComparison.Ordinal))
                await SetResidenceProvince(connection, transaction, id, submitted.ResidenceProvince, cancellationToken);

            await ReplaceResponsibilityProvinces(connection, transaction, id, submitted.ResponsibilityProvinces, submitted.ResponsibilityProvince, cancellationToken);
            foreach (var assignment in submitted.ReportingToAssignments.Where(item => item.ReportingTypeCode != "LEAVE_APPROVE"))
                await SetReportingTo(connection, transaction, id, assignment.ReportingTypeId,
                    assignment.ApproverEmployeeCode, cancellationToken);
            await InsertEmployeeActivityHistory(
                connection, transaction, id, "EMPLOYEE_INTERNAL_UPDATED",
                "แก้ไขข้อมูลภายในบริษัทโดยตรง", "EMPLOYEE", id,
                authenticatedEmployeeId, await ResolveEmployeeName(authenticatedEmployeeId, cancellationToken),
                cancellationToken, activityChanges);
            var queuedForLotusNotes = await QueueDirectEditForLotusNotes(
                connection, transaction, existing, activityChanges, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            if (queuedForLotusNotes) lotusNotesOutboxSignal.Notify();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await transaction.RollbackAsync(cancellationToken);
            return Conflict("Email นี้มีอยู่ในระบบแล้ว");
        }
        catch (PostgresException exception) when (
            exception.SqlState == "22023" &&
            exception.MessageText.StartsWith("Unknown work schedule", StringComparison.Ordinal))
        {
            await transaction.RollbackAsync(cancellationToken);
            return BadRequest(WorkScheduleValueValidator.InvalidMessage);
        }
        catch (ArgumentException exception)
        {
            await transaction.RollbackAsync(cancellationToken);
            return BadRequest(exception.Message);
        }

        if (isResigning &&
            !await pageAccessService.HasAccess(authenticatedEmployeeId, "EMPLOYEES_RESIGNED", cancellationToken))
            return NoContent();
        return await GetById(id, cancellationToken);
    }

    [HttpPut("{id:int}/direct/{section}")]
    public async Task<ActionResult<Employee>> UpdateDirectSection(
        int id,
        string section,
        Employee submitted,
        CancellationToken cancellationToken)
    {
        var actor = await ResolveAuthenticatedEmployeeId(cancellationToken);
        var normalizedSection = section.Trim().ToLowerInvariant();
        var permission = normalizedSection switch
        {
            "accounting" => "EDIT_ACCOUNTING",
            "work" => "EDIT_WORK_HISTORY",
            "education" => "EDIT_EDUCATION",
            "training" => "EDIT_TRAINING",
            _ => string.Empty
        };
        if (string.IsNullOrWhiteSpace(actor) || string.IsNullOrWhiteSpace(permission) ||
            !await actionPermissionService.HasPermission(
                actor, "EMPLOYEES", permission, cancellationToken))
            return Forbid();

        var existing = await FindById(id, cancellationToken);
        if (existing is null)
            return NotFound();
        var savingsLotteryNumber = submitted.SavingsLotteryNumber?.Trim();
        if (normalizedSection == "accounting" && savingsLotteryNumber?.Length > 50)
            return BadRequest("เลขสลากออมสินต้องไม่เกิน 50 ตัวอักษร");
        submitted.SavingsLotteryNumber = savingsLotteryNumber;
        var activityChanges = BuildDirectChanges(normalizedSection, existing, submitted);

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await CheckEmployeeEditable(connection, transaction, cancellationToken, employeeId: id) is { } editError)
            return editError;
        if (normalizedSection == "accounting")
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO public.employee_accounting_info AS accounting
                    (employee_id, bank_name, bank_branch, account_name, account_number,
                     account_type, promptpay_id, social_security_number,
                     taxpayer_identification_number, salary_account_number, savings_lottery_number)
                VALUES
                    (@id, @bank, @branch, @account_name, @account_number,
                     @account_type, @promptpay, @social_security, @taxpayer_id, @salary_account, NULLIF(@savings_lottery, ''))
                ON CONFLICT (employee_id) DO UPDATE SET
                    bank_name=EXCLUDED.bank_name, bank_branch=EXCLUDED.bank_branch,
                    account_name=EXCLUDED.account_name, account_number=EXCLUDED.account_number,
                    account_type=EXCLUDED.account_type, promptpay_id=EXCLUDED.promptpay_id,
                    social_security_number=EXCLUDED.social_security_number,
                    taxpayer_identification_number=EXCLUDED.taxpayer_identification_number,
                    salary_account_number=EXCLUDED.salary_account_number,
                    savings_lottery_number=NULLIF(COALESCE(@savings_lottery, accounting.savings_lottery_number), '')
                """, connection, transaction);
            command.Parameters.AddWithValue("id", (long)id);
            Add(command, "bank", submitted.BankName); Add(command, "branch", submitted.BankBranch);
            Add(command, "account_name", submitted.BankAccountName); Add(command, "account_number", submitted.BankAccountNumber);
            Add(command, "account_type", submitted.BankAccountType); Add(command, "promptpay", submitted.PromptPayId);
            Add(command, "social_security", submitted.SocialSecurityNumber);
            Add(command, "taxpayer_id", submitted.TaxpayerIdentificationNumber);
            Add(command, "salary_account", submitted.SalaryAccountNumber);
            command.Parameters.Add("savings_lottery", NpgsqlDbType.Text).Value = (object?)savingsLotteryNumber ?? DBNull.Value;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        else if (normalizedSection == "work")
        {
            await ReplaceWorkHistory(connection, transaction, id, submitted.WorkHistory ?? [], cancellationToken);
        }
        else if (normalizedSection == "education")
        {
            await ReplaceEducationHistory(connection, transaction, id, submitted.EducationHistory ?? [], cancellationToken);
        }
        else
        {
            await ReplaceTrainingHistory(connection, transaction, id, submitted.TrainingHistory ?? [], cancellationToken);
        }

        var actorName = await ResolveEmployeeName(actor, cancellationToken);
        await InsertEmployeeActivityHistory(
            connection, transaction, id, $"EMPLOYEE_{normalizedSection.ToUpperInvariant()}_UPDATED",
            normalizedSection == "education" ? "แก้ไขประวัติการศึกษาโดยตรง" : $"แก้ไข{normalizedSection}โดยตรง",
            "EMPLOYEE", id,
            actor, actorName, cancellationToken, activityChanges);
        var queuedForLotusNotes = await QueueDirectEditForLotusNotes(
            connection, transaction, existing, activityChanges, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (queuedForLotusNotes) lotusNotesOutboxSignal.Notify();
        return await GetById(id, cancellationToken);
    }

    private async Task<bool> QueueDirectEditForLotusNotes(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Employee existing,
        IReadOnlyCollection<EmployeeFieldChangeDto> changes, CancellationToken token)
    {
        if (changes.Count == 0) return false;

        var identity = await EmployeeEditRequestsController.GetLotusNotesIdentity(
            connection, transaction, existing.Id, token);
        if (!LotusNotesEmployeeOutbox.IsValidKey(identity.NationalId)) return false;
        var changesThaiNameParts = changes.Any(change => change.FieldKey is "firstName" or "lastName");
        var changesFullName = changes.Any(change => change.FieldKey == "thaiFullName");
        var name = changesThaiNameParts && !changesFullName
            ? $"{identity.FirstName} {identity.LastName}".Trim()
            : identity.EmployeeName;
        var bossNotesEmail = changes.Any(LotusNotesEmployeePayloadBuilder.IsBossChange)
            ? await LotusNotesEmployeeOutbox.FindBossNotesEmailAsync(connection, transaction,
                identity.SupervisorEmployeeId, identity.SupervisorName, token)
            : null;
        var payload = LotusNotesEmployeePayloadBuilder.BuildApprovedChanges(
            changes, name, identity.EmergencyContactAddress, identity.Addresses, bossNotesEmail);
        var previousKey = existing.NationalId?.Trim();
        var key = LotusNotesEmployeeOutbox.IsValidKey(previousKey) ? previousKey : identity.NationalId;
        return await LotusNotesEmployeeOutbox.QueueAsync(
            connection, transaction, configuration, "EMPLOYEE_UPDATED", null, existing.Id,
            existing.EmployeeCode, name, key, payload, token);
    }

    internal static async Task<ActionResult?> CheckEmployeeEditable(
        NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken,
        long? employeeId = null, string? employeeCode = null)
    {
        var key = employeeId.HasValue ? "id" : "employee_code";
        await using var employeeCommand = new NpgsqlCommand(
            $"SELECT id FROM public.employees WHERE {key} = @key FOR UPDATE", connection, transaction);
        employeeCommand.Parameters.AddWithValue("key", employeeId.HasValue
            ? (object)employeeId.Value
            : employeeCode!.Trim());
        if (await employeeCommand.ExecuteScalarAsync(cancellationToken) is not long id)
            return new NotFoundObjectResult("ไม่พบข้อมูลพนักงาน");

        await using var statusCommand = new NpgsqlCommand(
            "SELECT BTRIM(employee_status) FROM public.employee_company_info WHERE employee_id = @id FOR UPDATE",
            connection, transaction);
        statusCommand.Parameters.AddWithValue("id", id);
        var status = (await statusCommand.ExecuteScalarAsync(cancellationToken)) as string;
        return status == EmployeeStatusValues.Resigned
            ? new ConflictObjectResult("พนักงานที่ลาออกแล้วสามารถดูข้อมูลได้อย่างเดียว")
            : null;
    }

    internal static async Task<long?> ApplyApprovedChanges(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string employeeCode,
        IEnumerable<EmployeeFieldChangeDto> changes,
        CancellationToken cancellationToken)
    {
        long? employeeId;
        await using (var command = new NpgsqlCommand(
            "SELECT id FROM public.employees WHERE employee_code = @code FOR UPDATE", connection, transaction))
        {
            command.Parameters.AddWithValue("code", employeeCode);
            employeeId = (long?)await command.ExecuteScalarAsync(cancellationToken);
        }
        if (!employeeId.HasValue)
            return null;

        await ApplyEmployeeChanges(connection, transaction, employeeId.Value, changes, cancellationToken);
        return employeeId.Value;
    }

    private static async Task ApplyEmployeeChanges(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long employeeId,
        IEnumerable<EmployeeFieldChangeDto> changes,
        CancellationToken cancellationToken)
    {
        var syncMatchingAddresses = false;
        foreach (var change in changes)
        {
            await ApplyApprovedChange(connection, transaction, employeeId, change, cancellationToken);
            syncMatchingAddresses |= change.FieldKey == "personal.currentAddress" ||
                change.FieldKey.StartsWith("personal.residence", StringComparison.Ordinal) ||
                change.FieldKey.StartsWith("personal.idCard", StringComparison.Ordinal) ||
                change.FieldKey.StartsWith("personal.houseRegistration", StringComparison.Ordinal);
        }
        if (syncMatchingAddresses)
            await SyncMatchingAddresses(connection, transaction, employeeId, cancellationToken);
    }

    internal static async Task<Employee?> FindByEmail(
        NpgsqlDataSource source, string email, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email))
            return null;

        var normalizedEmail = email.Trim().ToUpperInvariant();

        long matchedId;
        await using (var command = source.CreateCommand(MicrosoftEmployeeAccess.LoginCandidatesSql))
        {
            command.Parameters.AddWithValue("email", normalizedEmail);

            var matchingIds = new List<long>(2);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                matchingIds.Add(reader.GetInt64(0));

            if (matchingIds.Count != 1)
                return null;
            matchedId = matchingIds[0];
        }

        return await FindById(source, checked((int)matchedId), cancellationToken);
    }

    internal static async Task<Employee?> FindByFullName(
        NpgsqlDataSource source, string fullName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            return null;

        var normalizedName = string.Join(' ', fullName
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToUpperInvariant();

        const string sql = """
            SELECT e.id
            FROM public.employees e
            JOIN public.employee_basic_info b ON b.employee_id = e.id
            WHERE e.is_active = TRUE
              AND @name IN
                  (REGEXP_REPLACE(UPPER(BTRIM(COALESCE(b.full_name_th, ''))), '\s+', ' ', 'g'),
                   REGEXP_REPLACE(UPPER(BTRIM(COALESCE(b.full_name_en, ''))), '\s+', ' ', 'g'),
                   REGEXP_REPLACE(UPPER(BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th))), '\s+', ' ', 'g'),
                   REGEXP_REPLACE(UPPER(BTRIM(CONCAT_WS(' ', b.first_name_en, b.last_name_en))), '\s+', ' ', 'g'))
            ORDER BY e.id
            LIMIT 2
            """;
        long matchedId;
        await using (var command = source.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("name", normalizedName);

            var matchingIds = new List<long>(2);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                matchingIds.Add(reader.GetInt64(0));

            if (matchingIds.Count != 1)
                return null;
            matchedId = matchingIds[0];
        }

        return await FindById(source, checked((int)matchedId), cancellationToken);
    }

    private async Task<Employee?> FindById(int id, CancellationToken cancellationToken) =>
        await FindById(dataSource, id, cancellationToken);

    private static string EnglishNameMatches(string parameter) => $"""
        strpos(
            lower(regexp_replace(concat_ws(chr(31), b.full_name_en,
                concat_ws(' ', btrim(b.first_name_en), btrim(b.last_name_en))), '[[:space:]]+', ' ', 'g')),
            lower(regexp_replace({parameter}, '[[:space:]]+', ' ', 'g'))
        ) > 0
        """;

    private static readonly string ListKeywordPredicate = $"""
           AND (
                strpos(lower(concat_ws(chr(31),
                    CASE WHEN BTRIM(e.employee_code) ~ '^[0-9]+$' AND length(BTRIM(e.employee_code)) < {EmployeeCodeFormat.Length}
                         THEN lpad(BTRIM(e.employee_code), {EmployeeCodeFormat.Length}, '0') ELSE BTRIM(e.employee_code) END,
                    b.title, COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                                      BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th))),
                    b.nickname, c.email2, c.company_mobile, b.personal_mobile, c.internal_extension,
                    c.position_name, c.business_unit, c.department, c.supervisor_name, c.leave_approver_name,
                    {ListResponsibilityProvince}, c.branch_name,
                    (SELECT p.residence_province FROM public.employee_personal_info p WHERE p.employee_id=e.id),
                    to_char(c.start_date, 'DD/MM/YYYY'), to_char(c.start_date, 'YYYY-MM-DD'),
                    {ListBrands}, {ListCommGroups}, c.checklist_type
                )), lower(@keyword)) > 0
                OR {EnglishNameMatches("@keyword")}
                OR EXISTS (
                    SELECT 1
                    FROM public.employee_reporting_to relation
                    JOIN public.system_master_items type ON type.id=relation.reporting_type_id
                    JOIN public.employee_basic_info approver ON approver.employee_id=relation.approver_employee_id
                    WHERE relation.employee_id=e.id
                      AND type.category_code='REPORTING_TO_TYPE' AND type.is_active=TRUE
                      AND type.item_code <> 'LEAVE_APPROVE'
                      AND strpos(lower(COALESCE(NULLIF(BTRIM(approver.full_name_th), ''),
                                       BTRIM(CONCAT_WS(' ', approver.first_name_th, approver.last_name_th)))),
                                 lower(@keyword)) > 0
                )
           )
        """;

    private static string BuildListWhere(bool hasKeyword) => $"""
         WHERE e.is_active = TRUE
           AND COALESCE(BTRIM(c.employee_status), '') <> 'ลาออก'
           AND (@employee_code = '' OR e.employee_code = @employee_code)
           AND {ListCompanyFilterSql}
           AND (cardinality(@business_unit)=0 OR BTRIM(COALESCE(c.business_unit, '')) = ANY(@business_unit))
           AND (cardinality(@department)=0 OR BTRIM(COALESCE(c.department, '')) = ANY(@department))
           AND (cardinality(@position)=0 OR BTRIM(COALESCE(c.position_name, '')) = ANY(@position))
           AND (@extension = '' OR COALESCE(c.internal_extension, '') ILIKE '%' || @extension || '%')
           AND (@supervisor = '' OR strpos(lower(c.supervisor_name), lower(@supervisor)) > 0)
           AND (@supervisor_code = '' OR BTRIM(c.supervisor_employee_id) = @supervisor_code OR (
                NULLIF(BTRIM(c.supervisor_employee_id), '') IS NULL AND EXISTS (
                    SELECT 1
                    FROM public.employees supervisor
                    JOIN public.employee_basic_info b ON b.employee_id=supervisor.id
                    WHERE supervisor.employee_code=@supervisor_code
                      AND REGEXP_REPLACE(UPPER(BTRIM(COALESCE(c.supervisor_name, ''))), '\s+', ' ', 'g')
                          = ANY({PageAccessService.ManagerNameAliasesSql})
                )
           ))
           AND (cardinality(@province)=0 OR
                EXISTS (
                    SELECT 1 FROM public.employee_responsibility_provinces province_link
                    JOIN public.system_master_items province ON province.id=province_link.province_id
                    WHERE province_link.employee_id=e.id AND LOWER(BTRIM(province.name_th)) IN (SELECT LOWER(filter_value) FROM unnest(@province) AS filter_value)
                ) OR EXISTS (
                    SELECT 1 FROM regexp_split_to_table(COALESCE(c.responsibility_province,''), '[,|;]') value
                    WHERE LOWER(BTRIM(value)) IN (SELECT LOWER(filter_value) FROM unnest(@province) AS filter_value)
                ))
           AND ((cardinality(@product_bu)=0 AND cardinality(@brand)=0 AND cardinality(@comm_group)=0) OR EXISTS (
                SELECT 1
                FROM public.employee_product_targets target
                JOIN public.product_business_units product_bu
                  ON product_bu.id=target.product_business_unit_id AND product_bu.is_active=TRUE
                JOIN public.brands brand ON brand.id=target.brand_id AND brand.is_active=TRUE
                JOIN public.comm_groups comm ON comm.id=target.comm_group_id AND comm.is_active=TRUE
                WHERE target.employee_id=e.id AND target.is_current=TRUE
                  AND (cardinality(@product_bu)=0 OR LOWER(BTRIM(product_bu.product_business_unit_name)) IN (SELECT LOWER(filter_value) FROM unnest(@product_bu) AS filter_value))
                  AND (cardinality(@brand)=0 OR LOWER(BTRIM(brand.brand_name)) IN (SELECT LOWER(filter_value) FROM unnest(@brand) AS filter_value))
                  AND (cardinality(@comm_group)=0 OR LOWER(BTRIM(comm.comm_group_name)) IN (SELECT LOWER(filter_value) FROM unnest(@comm_group) AS filter_value))
           ))
        """ + (hasKeyword ? "\n" + ListKeywordPredicate : string.Empty);

    private static void AddListFilterParameters(
        NpgsqlCommand command, EmployeeListFilterRequest request, string? keyword)
    {
        command.Parameters.AddWithValue("employee_code", (request.EmployeeCode ?? string.Empty).Trim());
        command.Parameters.AddWithValue("company", NormalizeFilterValues(request.Companies));
        command.Parameters.AddWithValue("business_unit", NormalizeFilterValues(request.BusinessUnits, request.BusinessUnit));
        command.Parameters.AddWithValue("department", NormalizeFilterValues(request.Departments, request.Department));
        command.Parameters.AddWithValue("position", NormalizeFilterValues(request.Positions, request.Position));
        command.Parameters.AddWithValue("extension", (request.InternalExtension ?? string.Empty).Trim());
        command.Parameters.AddWithValue("supervisor", (request.SupervisorName ?? string.Empty).Trim());
        command.Parameters.AddWithValue("supervisor_code", (request.SupervisorEmployeeCode ?? string.Empty).Trim());
        command.Parameters.AddWithValue("province", NormalizeFilterValues(request.ResponsibilityProvinces, request.ResponsibilityProvince));
        command.Parameters.AddWithValue("product_bu", NormalizeFilterValues(request.ProductBusinessUnits, request.ProductBusinessUnit));
        command.Parameters.AddWithValue("brand", NormalizeFilterValues(request.Brands, request.Brand));
        command.Parameters.AddWithValue("comm_group", NormalizeFilterValues(request.CommGroups, request.CommGroup));
        if (!string.IsNullOrEmpty(keyword))
            command.Parameters.AddWithValue("keyword", keyword);
    }

    private static string[] NormalizeFilterValues(IEnumerable<string>? values, string? legacyValue = null) =>
        (values ?? []).Append(legacyValue ?? string.Empty)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private async Task<List<string>> ReadDistinctValuesWithParameters(
        string sql,
        IReadOnlyList<(string Name, object Value)> parameters,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand(sql);
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        var values = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!reader.IsDBNull(0)) values.Add(reader.GetString(0));
        }
        return values;
    }

    private static async Task<Employee?> FindById(
        NpgsqlDataSource source, int id, CancellationToken cancellationToken)
    {
        Employee? employee;
        await using (var command = source.CreateCommand(BaseSelect + " WHERE e.id = @id"))
        {
            command.Parameters.AddWithValue("id", (long)id);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            employee = await reader.ReadAsync(cancellationToken) ? ReadBaseEmployee(reader) : null;
        }
        if (employee is null)
            return null;
        await LoadEmployeeDetails(source, new Dictionary<long, Employee> { [employee.Id] = employee }, cancellationToken);
        return employee;
    }

    private static Employee ReadBaseEmployee(NpgsqlDataReader reader) => new()
    {
        Id = checked((int)reader.GetInt64(0)), EmployeeCode = S(reader, 1),
        Title = S(reader, 2), FirstName = S(reader, 3), LastName = S(reader, 4),
        ThaiFullName = S(reader, 5), EnglishFullName = S(reader, 8), Nickname = S(reader, 9),
        Email = S(reader, 10), PersonalMobile = S(reader, 11), HomePhone = S(reader, 12),
        ProfileImageDataUrl = S(reader, 13), Company = S(reader, 14, S(reader, 15)),
        BusinessUnit = S(reader, 16), Division = S(reader, 17), Department = S(reader, 18),
        Section = S(reader, 19), Position = S(reader, 20), JobCode = S(reader, 21),
        SupervisorName = S(reader, 22), LeaveApproverName = S(reader, 23),
        FunctionalSupervisorName = S(reader, 24), BuddyName = S(reader, 25),
        EmploymentType = S(reader, 26), WorkSchedule = S(reader, 27), WorkLocation = S(reader, 28),
        EmployeeStatus = EmployeeStatusValues.Normalize(S(reader, 29)), InternalExtension = S(reader, 30), DirectPhone = S(reader, 31),
        CompanyMobile = S(reader, 32), MacAddress = S(reader, 33), BranchCode = S(reader, 34),
        BranchName = S(reader, 35), ResponsibilityProvince = S(reader, 36),
        ResponsibilityProvinces = SplitResponsibilityProvinces(S(reader, 36)),
        ChecklistType = S(reader, 37), ProductsResponsible = S(reader, 38),
        StartDate = D(reader, 39) ?? default, AppointmentDate = D(reader, 40),
        ProvidentFundStartDate = D(reader, 41), WorkExperienceType = S(reader, 42),
        HasCompanyParking = B(reader, 43), CanTravelUpcountry = B(reader, 44),
        LotusNotesEmail = S(reader, 45), ExcludeAttendanceCalculation = reader.GetBoolean(46),
        SupervisorEmployeeId = S(reader, 47), LeaveApproverEmployeeId = S(reader, 48),
        Brand = S(reader, 49), Brands = SplitResponsibilityProvinces(S(reader, 49)),
        CommGroup = S(reader, 50), CommGroups = SplitResponsibilityProvinces(S(reader, 50)),
        Email2 = S(reader, 51), BuddyEmployeeId = S(reader, 52), LastWorkingDate = D(reader, 53)
    };

    private async Task<string?> LoadCurrentWorkScheduleDisplay(int employeeId, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH assignment AS (
                SELECT master_item_id
                FROM public.employee_work_schedule_assignments
                WHERE employee_id = @employee_id AND effective_from <= @today
                ORDER BY effective_from DESC LIMIT 1
            ), current_version AS (
                SELECT version.id
                FROM assignment
                JOIN public.work_schedule_versions version ON version.master_item_id = assignment.master_item_id
                WHERE version.effective_from <= @today
                ORDER BY version.effective_from DESC LIMIT 1
            ), time_groups AS (
                SELECT start_time, end_time, MIN(iso_day_of_week) AS first_day,
                       MAX(iso_day_of_week) AS last_day, COUNT(*) AS day_count,
                       STRING_AGG(day_names[iso_day_of_week], '/' ORDER BY iso_day_of_week) AS combined_days,
                       day_names
                FROM current_version
                JOIN public.work_schedule_days day ON day.version_id = current_version.id
                CROSS JOIN (VALUES (ARRAY['จ.','อ.','พ.','พฤ.','ศ.','ส.','อา.'])) names(day_names)
                GROUP BY start_time, end_time, day_names
            )
            SELECT STRING_AGG(
                       CASE WHEN first_day = last_day THEN day_names[first_day]
                            WHEN day_count = last_day - first_day + 1 THEN day_names[first_day] || '–' || day_names[last_day]
                            ELSE combined_days END
                       || ' ' || LEFT(start_time::text, 5) || '–' || LEFT(end_time::text, 5),
                       ', ' ORDER BY first_day
                   ) || ' น.'
            FROM time_groups
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", (long)employeeId);
        command.Parameters.AddWithValue("today", DateOnly.FromDateTime(DateTime.UtcNow.AddHours(7)));
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private const string ReportingToSelect = """
            SELECT type.id, type.item_code, type.name_th,
                   COALESCE(approver.employee_code, ''),
                   COALESCE(NULLIF(BTRIM(b.full_name_th), ''),
                            BTRIM(CONCAT_WS(' ', b.first_name_th, b.last_name_th)), ''), requested.employee_id
            FROM unnest(@ids) AS requested(employee_id)
            CROSS JOIN public.system_master_items type
            LEFT JOIN public.employee_reporting_to relation
                ON relation.reporting_type_id = type.id AND relation.employee_id = requested.employee_id
            LEFT JOIN public.employees approver ON approver.id = relation.approver_employee_id
            LEFT JOIN public.employee_basic_info b ON b.employee_id = approver.id
            WHERE type.category_code = 'REPORTING_TO_TYPE' AND type.is_active = TRUE
            ORDER BY type.display_order, type.id
            """;

    private static void ReadReportingTo(Employee employee, NpgsqlDataReader reader) =>
        employee.ReportingToAssignments.Add(new EmployeeReportingTo
        {
            ReportingTypeId = reader.GetInt64(0),
            ReportingTypeCode = reader.GetString(1),
            ReportingTypeName = reader.GetString(2),
            ApproverEmployeeCode = reader.GetString(3),
            ApproverName = reader.GetString(4)
        });

    private static async Task SetReportingTo(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long employeeId,
        long typeId, string? approverCode, CancellationToken token)
    {
        await using var validateType = new NpgsqlCommand("""
            SELECT item_code FROM public.system_master_items
            WHERE id = @type_id AND category_code = 'REPORTING_TO_TYPE' AND is_active = TRUE
            """, connection, transaction);
        validateType.Parameters.AddWithValue("type_id", typeId);
        var typeCode = (string?)await validateType.ExecuteScalarAsync(token);
        if (typeCode is null || typeCode == "LEAVE_APPROVE")
            throw new ArgumentException("ประเภท Reporting To ไม่ถูกต้อง");

        var code = approverCode?.Trim() ?? string.Empty;
        if (code.Length == 0)
        {
            await using var delete = new NpgsqlCommand("""
                DELETE FROM public.employee_reporting_to
                WHERE employee_id = @employee_id AND reporting_type_id = @type_id
                """, connection, transaction);
            delete.Parameters.AddWithValue("employee_id", employeeId);
            delete.Parameters.AddWithValue("type_id", typeId);
            await delete.ExecuteNonQueryAsync(token);
            return;
        }

        await using var upsert = new NpgsqlCommand("""
            INSERT INTO public.employee_reporting_to
                (employee_id, reporting_type_id, approver_employee_id)
            SELECT @employee_id, @type_id, id FROM public.employees
            WHERE employee_code = @approver_code AND is_active = TRUE AND id <> @employee_id
            ON CONFLICT (employee_id, reporting_type_id)
            DO UPDATE SET approver_employee_id = EXCLUDED.approver_employee_id,
                          updated_at = CURRENT_TIMESTAMP
            """, connection, transaction);
        upsert.Parameters.AddWithValue("employee_id", employeeId);
        upsert.Parameters.AddWithValue("type_id", typeId);
        upsert.Parameters.AddWithValue("approver_code", code);
        if (await upsert.ExecuteNonQueryAsync(token) == 0)
            throw new ArgumentException("ไม่พบพนักงานที่เลือกเป็น Reporting To");
    }

    internal static bool TryGetReportingTypeId(string fieldKey, out long typeId)
    {
        const string prefix = "internal.reportingTo.";
        typeId = 0;
        return fieldKey.StartsWith(prefix, StringComparison.Ordinal) &&
            long.TryParse(fieldKey.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out typeId) &&
            typeId > 0;
    }

    private const string PersonalSelect = """
            SELECT national_id, birth_date, gender, religion, blood_type, residence_province, current_address,
                   id_card_address, house_registration_address,
                   emergency_contact_name, emergency_contact_phone, emergency_contact_address,
                   residence_district, residence_subdistrict, residence_postal_code,
                   id_card_same_as_current, id_card_province, id_card_district,
                   id_card_subdistrict, id_card_postal_code,
                   house_registration_same_as_current, house_registration_province,
                   house_registration_district, house_registration_subdistrict,
                   house_registration_postal_code,
                   emergency_contact_province, emergency_contact_district,
                   emergency_contact_subdistrict, emergency_contact_postal_code,
                   house_registration_same_as_id_card, employee_id
            FROM public.employee_personal_info
            """;

    internal static async Task LoadPersonal(NpgsqlDataSource source, Employee employee, CancellationToken token)
    {
        await using var command = source.CreateCommand(PersonalSelect + " WHERE employee_id = @id");
        command.Parameters.AddWithValue("id", (long)employee.Id);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (await reader.ReadAsync(token)) ReadPersonal(employee, reader);
    }

    private static void ReadPersonal(Employee employee, NpgsqlDataReader reader)
    {
        employee.NationalId = S(reader, 0); employee.BirthDate = D(reader, 1);
        employee.Gender = S(reader, 2); employee.Religion = S(reader, 3); employee.BloodType = S(reader, 4);
        employee.ResidenceProvince = S(reader, 5); employee.CurrentAddress = S(reader, 6);
        employee.IdCardAddress = S(reader, 7); employee.HouseRegistrationAddress = S(reader, 8);
        employee.EmergencyContactName = S(reader, 9); employee.EmergencyContactPhone = S(reader, 10);
        employee.EmergencyContactAddress = S(reader, 11);
        employee.ResidenceDistrict = S(reader, 12); employee.ResidenceSubdistrict = S(reader, 13);
        employee.ResidencePostalCode = S(reader, 14);
        employee.IdCardSameAsCurrent = reader.GetBoolean(15);
        employee.IdCardProvince = S(reader, 16); employee.IdCardDistrict = S(reader, 17);
        employee.IdCardSubdistrict = S(reader, 18); employee.IdCardPostalCode = S(reader, 19);
        employee.HouseRegistrationSameAsCurrent = reader.GetBoolean(20);
        employee.HouseRegistrationProvince = S(reader, 21); employee.HouseRegistrationDistrict = S(reader, 22);
        employee.HouseRegistrationSubdistrict = S(reader, 23); employee.HouseRegistrationPostalCode = S(reader, 24);
        employee.EmergencyContactProvince = S(reader, 25); employee.EmergencyContactDistrict = S(reader, 26);
        employee.EmergencyContactSubdistrict = S(reader, 27); employee.EmergencyContactPostalCode = S(reader, 28);
        employee.HouseRegistrationSameAsIdCard = reader.GetBoolean(29);
    }

    private const string FamilySelect = """
            SELECT family_member_name, family_relationship, family_phone, family_occupation,
                   marital_status, is_marriage_registered, spouse_title, spouse_name, marriage_date,
                   spouse_has_income, spouse_national_id, spouse_passport_id, spouse_passport_name,
                   spouse_passport_file_name, uneducated_child_count, studying_child_count,
                   life_insurance_amount, parent_support_deduction_amount,
                   spouse_parent_deduction_amount, current_address_map_url, employee_id
            FROM public.employee_family_info
            """;

    private static void ReadFamily(Employee employee, NpgsqlDataReader reader)
    {
        employee.FamilyMemberName=S(reader,0); employee.FamilyRelationship=S(reader,1);
        employee.FamilyPhone=S(reader,2); employee.FamilyOccupation=S(reader,3);
        employee.MaritalStatus=S(reader,4); employee.IsMarriageRegistered=B(reader,5);
        employee.SpouseTitle=S(reader,6); employee.SpouseName=S(reader,7); employee.MarriageDate=D(reader,8);
        employee.SpouseHasIncome=B(reader,9); employee.SpouseNationalId=S(reader,10);
        employee.SpousePassportId=S(reader,11); employee.SpousePassportName=S(reader,12);
        employee.SpousePassportFileName=S(reader,13); employee.UneducatedChildCount=I(reader,14);
        employee.StudyingChildCount=I(reader,15); employee.LifeInsuranceAmount=M(reader,16);
        employee.ParentSupportDeductionAmount=M(reader,17); employee.SpouseParentSupportDeductionAmount=M(reader,18);
        employee.CurrentAddressMapUrl=S(reader,19);
    }

    private const string AccountingSelect = """
            SELECT bank_name, bank_branch, account_name, account_number,
                   account_type, promptpay_id, social_security_number,
                   taxpayer_identification_number, salary_account_number, savings_lottery_number, employee_id
            FROM public.employee_accounting_info
            """;

    private static void ReadAccounting(Employee employee, NpgsqlDataReader reader)
    {
        employee.BankName = S(reader, 0);
        employee.BankBranch = S(reader, 1);
        employee.BankAccountName = S(reader, 2);
        employee.BankAccountNumber = S(reader, 3);
        employee.BankAccountType = S(reader, 4);
        employee.PromptPayId = S(reader, 5);
        employee.SocialSecurityNumber = S(reader, 6);
        employee.TaxpayerIdentificationNumber = S(reader, 7);
        employee.SalaryAccountNumber = S(reader, 8);
        employee.SavingsLotteryNumber = S(reader, 9);
    }

    private static async Task LoadEmployeeDetails(
        NpgsqlDataSource source, IReadOnlyDictionary<long, Employee> employees, CancellationToken token)
    {
        const string employeeFilter = " WHERE employee_id = ANY(@ids)";
        const string historyOrder = " ORDER BY employee_id, display_order";
        (string Sql, Action<Employee, NpgsqlDataReader> Read)[] sections =
        [
            (ReportingToSelect, ReadReportingTo),
            (PersonalSelect + employeeFilter, ReadPersonal),
            (FamilySelect + employeeFilter, ReadFamily),
            (AccountingSelect + employeeFilter, ReadAccounting),
            ("SELECT period_text, business_unit, department_name, position_name, brand_name, comm_group_name, company_name, employee_id " +
                "FROM public.employee_work_history" + employeeFilter + historyOrder,
                (employee, reader) => employee.WorkHistory.Add(new EmployeeWorkHistoryItem
                {
                    Period = S(reader, 0), BusinessUnit = S(reader, 1), Department = S(reader, 2), Position = S(reader, 3),
                    Brand = S(reader, 4), CommGroup = S(reader, 5), Company = S(reader, 6)
                })),
            ("SELECT education_level, institution_name, major_name, graduation_year, employee_id " +
                "FROM public.employee_education_history" + employeeFilter + historyOrder,
                (employee, reader) => employee.EducationHistory.Add(new EmployeeEducationItem
                {
                    Level = S(reader, 0), Institution = S(reader, 1), Major = S(reader, 2), GraduationYear = S(reader, 3)
                })),
            ("SELECT course_name, training_period, location_name, expense, certificate, exam_fee, employee_id " +
                "FROM public.employee_training_history" + employeeFilter + historyOrder,
                (employee, reader) => employee.TrainingHistory.Add(new EmployeeTrainingItem
                {
                    CourseName = S(reader, 0), TrainingPeriod = S(reader, 1), Location = S(reader, 2),
                    Expense = M(reader, 3), Certificate = S(reader, 4), ExamFee = M(reader, 5)
                }))
        ];

        var ids = employees.Keys.ToArray();
        await using var connection = await source.OpenConnectionAsync(token);
        await using var batch = new NpgsqlBatch(connection);
        foreach (var section in sections)
        {
            var command = new NpgsqlBatchCommand(section.Sql);
            command.Parameters.AddWithValue("ids", ids);
            batch.BatchCommands.Add(command);
        }

        await using var reader = await batch.ExecuteReaderAsync(token);
        for (var index = 0; index < sections.Length; index++)
        {
            if (index > 0 && !await reader.NextResultAsync(token))
                throw new InvalidOperationException("An employee detail result set was missing.");

            var employeeIdOrdinal = reader.GetOrdinal("employee_id");
            while (await reader.ReadAsync(token))
                sections[index].Read(employees[reader.GetInt64(employeeIdOrdinal)], reader);
        }
    }

    private static async Task<long> InsertEmployee(NpgsqlConnection c, NpgsqlTransaction t, Employee e, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("INSERT INTO public.employees(employee_code,is_active,source_system) VALUES(@code,TRUE,'HR_APP') RETURNING id", c, t);
        command.Parameters.AddWithValue("code", e.EmployeeCode.Trim());
        return (long)(await command.ExecuteScalarAsync(token))!;
    }

    private static async Task UpsertEmployeeTabs(NpgsqlConnection c, NpgsqlTransaction t, Employee e, CancellationToken token)
    {
        const string basic = """
            INSERT INTO public.employee_basic_info(employee_id,title,first_name_th,last_name_th,full_name_th,full_name_en,nickname,email_alias,email_address,personal_mobile,home_phone,profile_image_data)
            VALUES(@id,@title,@first,@last,@thai,@english,@nickname,@lotus_notes_email,@email,@mobile,@home,@image)
            """;
        await using (var command = new NpgsqlCommand(basic,c,t)) { command.Parameters.AddWithValue("id",(long)e.Id); Add(command,"title",e.Title); Add(command,"first",e.FirstName); Add(command,"last",e.LastName); Add(command,"thai",e.ThaiFullName); Add(command,"english",e.EnglishFullName); Add(command,"nickname",e.Nickname); Add(command,"lotus_notes_email",e.LotusNotesEmail); Add(command,"email",e.Email); Add(command,"mobile",e.PersonalMobile); Add(command,"home",e.HomePhone); Add(command,"image",e.ProfileImageDataUrl); await command.ExecuteNonQueryAsync(token); }
        const string company = """
            INSERT INTO public.employee_company_info(employee_id,email2,company_name,business_unit,division,department,section_name,position_name,job_code,supervisor_name,supervisor_employee_id,leave_approver_name,leave_approver_employee_id,functional_supervisor_name,buddy_name,buddy_employee_id,employment_type,work_schedule,work_location,employee_status,internal_extension,direct_phone,company_mobile,mac_address,branch_code,branch_name,responsibility_province,checklist_type,products_responsible,start_date,appointment_date,provident_fund_start_date,work_experience_type,has_company_parking,can_travel_upcountry,exclude_attendance_calculation)
            VALUES(@id,@email2,@company,@bu,@division,@department,@section,@position,@job,@supervisor,@supervisor_employee_id,@approver,@leave_approver_employee_id,@functional,@buddy,@buddy_employee_id,@employment,@schedule,@location,@status,@extension,@direct,@company_mobile,@mac,@branch_code,@branch_name,@province,@checklist,@products,@start,@appointment,@fund,@experience,@parking,@travel,@exclude_attendance)
            """;
        await using (var command = new NpgsqlCommand(company,c,t)) { command.Parameters.AddWithValue("id",(long)e.Id); Add(command,"email2",e.Email2); Add(command,"company",e.Company); Add(command,"bu",e.BusinessUnit); Add(command,"division",e.Division); Add(command,"department",e.Department); Add(command,"section",e.Section); Add(command,"position",e.Position); Add(command,"job",e.JobCode); Add(command,"supervisor",e.SupervisorName); Add(command,"supervisor_employee_id",e.SupervisorEmployeeId); Add(command,"approver",e.LeaveApproverName); Add(command,"leave_approver_employee_id",e.LeaveApproverEmployeeId); Add(command,"functional",e.FunctionalSupervisorName); Add(command,"buddy",e.BuddyName); Add(command,"buddy_employee_id",e.BuddyEmployeeId); Add(command,"employment",e.EmploymentType); Add(command,"schedule",e.WorkSchedule); Add(command,"location",e.WorkLocation); Add(command,"status",e.EmployeeStatus); Add(command,"extension",e.InternalExtension); Add(command,"direct",e.DirectPhone); Add(command,"company_mobile",e.CompanyMobile); Add(command,"mac",e.MacAddress); Add(command,"branch_code",e.BranchCode); Add(command,"branch_name",e.BranchName); Add(command,"province",JoinResponsibilityProvinces(e.ResponsibilityProvinces,e.ResponsibilityProvince)); Add(command,"checklist",e.ChecklistType); Add(command,"products",e.ProductsResponsible); AddDate(command,"start",e.StartDate==default?null:e.StartDate); AddDate(command,"appointment",e.AppointmentDate); AddDate(command,"fund",e.ProvidentFundStartDate); Add(command,"experience",e.WorkExperienceType); AddBoolean(command,"parking",e.HasCompanyParking); AddBoolean(command,"travel",e.CanTravelUpcountry); command.Parameters.AddWithValue("exclude_attendance",e.ExcludeAttendanceCalculation); await command.ExecuteNonQueryAsync(token); }
        const string personal = """
            INSERT INTO public.employee_personal_info(
                employee_id,national_id,birth_date,gender,religion,blood_type,
                residence_province,residence_district,residence_subdistrict,residence_postal_code,current_address,
                id_card_address,id_card_same_as_current,id_card_province,id_card_district,id_card_subdistrict,id_card_postal_code,
                house_registration_address,house_registration_same_as_current,house_registration_province,
                house_registration_district,house_registration_subdistrict,house_registration_postal_code,
                emergency_contact_name,emergency_contact_phone,emergency_contact_address,
                emergency_contact_province,emergency_contact_district,emergency_contact_subdistrict,emergency_contact_postal_code)
            VALUES(
                @id,@national_id,@birth_date,@gender,@religion,@blood,
                @province,@district,@subdistrict,@postal_code,@current,
                @id_address,@id_same,@id_province,@id_district,@id_subdistrict,@id_postal,
                @house,@house_same,@house_province,@house_district,@house_subdistrict,@house_postal,
                @emergency,@phone,@emergency_address,@emergency_province,@emergency_district,@emergency_subdistrict,@emergency_postal_code)
            """;
        await using (var command = new NpgsqlCommand(personal,c,t)) { command.Parameters.AddWithValue("id",(long)e.Id); Add(command,"national_id",e.NationalId); AddDate(command,"birth_date",e.BirthDate); Add(command,"gender",e.Gender); Add(command,"religion",e.Religion); Add(command,"blood",e.BloodType); Add(command,"province",e.ResidenceProvince); Add(command,"district",e.ResidenceDistrict); Add(command,"subdistrict",e.ResidenceSubdistrict); Add(command,"postal_code",e.ResidencePostalCode); Add(command,"current",e.CurrentAddress); Add(command,"id_address",e.IdCardSameAsCurrent?e.CurrentAddress:e.IdCardAddress); command.Parameters.AddWithValue("id_same",e.IdCardSameAsCurrent); Add(command,"id_province",e.IdCardSameAsCurrent?e.ResidenceProvince:e.IdCardProvince); Add(command,"id_district",e.IdCardSameAsCurrent?e.ResidenceDistrict:e.IdCardDistrict); Add(command,"id_subdistrict",e.IdCardSameAsCurrent?e.ResidenceSubdistrict:e.IdCardSubdistrict); Add(command,"id_postal",e.IdCardSameAsCurrent?e.ResidencePostalCode:e.IdCardPostalCode); Add(command,"house",e.HouseRegistrationSameAsCurrent?e.CurrentAddress:e.HouseRegistrationAddress); command.Parameters.AddWithValue("house_same",e.HouseRegistrationSameAsCurrent); Add(command,"house_province",e.HouseRegistrationSameAsCurrent?e.ResidenceProvince:e.HouseRegistrationProvince); Add(command,"house_district",e.HouseRegistrationSameAsCurrent?e.ResidenceDistrict:e.HouseRegistrationDistrict); Add(command,"house_subdistrict",e.HouseRegistrationSameAsCurrent?e.ResidenceSubdistrict:e.HouseRegistrationSubdistrict); Add(command,"house_postal",e.HouseRegistrationSameAsCurrent?e.ResidencePostalCode:e.HouseRegistrationPostalCode); Add(command,"emergency",e.EmergencyContactName); Add(command,"phone",e.EmergencyContactPhone); Add(command,"emergency_address",e.EmergencyContactAddress); Add(command,"emergency_province",e.EmergencyContactProvince); Add(command,"emergency_district",e.EmergencyContactDistrict); Add(command,"emergency_subdistrict",e.EmergencyContactSubdistrict); Add(command,"emergency_postal_code",e.EmergencyContactPostalCode); await command.ExecuteNonQueryAsync(token); }
        await using (var command = new NpgsqlCommand("INSERT INTO public.employee_family_info(employee_id,marital_status,family_member_name,family_relationship,family_phone,family_occupation,current_address_map_url) VALUES(@id,@marital,@name,@relationship,@phone,@occupation,@map)",c,t)) { command.Parameters.AddWithValue("id",(long)e.Id); Add(command,"marital",e.MaritalStatus); Add(command,"name",e.FamilyMemberName); Add(command,"relationship",e.FamilyRelationship); Add(command,"phone",e.FamilyPhone); Add(command,"occupation",e.FamilyOccupation); Add(command,"map",e.CurrentAddressMapUrl); await command.ExecuteNonQueryAsync(token); }
        await InsertAccountingInfo(c, t, e.Id, e, token);
    }

    internal static async Task InsertAccountingInfo(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long id, Employee employee,
        CancellationToken cancellationToken)
    {
        await using (var command = new NpgsqlCommand("""
            INSERT INTO public.employee_accounting_info
                (employee_id, bank_name, bank_branch, account_name, account_number,
                 account_type, promptpay_id, social_security_number, taxpayer_identification_number,
                 salary_account_number, savings_lottery_number)
            VALUES
                (@id, @bank, @branch, @account_name, @account_number,
                 @account_type, @promptpay, @social_security, @taxpayer_id,
                 @salary_account, @savings_lottery)
            """, connection, transaction))
        {
            command.Parameters.AddWithValue("id", id);
            Add(command, "bank", employee.BankName);
            Add(command, "branch", employee.BankBranch);
            Add(command, "account_name", employee.BankAccountName);
            Add(command, "account_number", employee.BankAccountNumber);
            Add(command, "account_type", employee.BankAccountType);
            Add(command, "promptpay", employee.PromptPayId);
            Add(command, "social_security", employee.SocialSecurityNumber);
            Add(command, "taxpayer_id", employee.TaxpayerIdentificationNumber);
            Add(command, "salary_account", employee.SalaryAccountNumber);
            Add(command, "savings_lottery", employee.SavingsLotteryNumber);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task ReplaceHistories(NpgsqlConnection c, NpgsqlTransaction t, int id, Employee e, CancellationToken token)
    { await ReplaceWorkHistory(c,t,id,e.WorkHistory??[],token); await ReplaceEducationHistory(c,t,id,e.EducationHistory??[],token); await ReplaceTrainingHistory(c,t,id,e.TrainingHistory??[],token); }
    private static async Task ReplaceWorkHistory(NpgsqlConnection c,NpgsqlTransaction t,long id,IReadOnlyList<EmployeeWorkHistoryItem> rows,CancellationToken token) { await Delete(c,t,"employee_work_history",id,token); for(var i=0;i<rows.Count;i++){ await using var q=new NpgsqlCommand("INSERT INTO public.employee_work_history(employee_id,display_order,period_text,business_unit,department_name,position_name,brand_name,comm_group_name,company_name) VALUES(@id,@order,@period,@bu,@department,@position,@brand,@comm_group,@company)",c,t); q.Parameters.AddWithValue("id",id); q.Parameters.AddWithValue("order",i+1); Add(q,"period",rows[i].Period); Add(q,"bu",rows[i].BusinessUnit); Add(q,"department",rows[i].Department); Add(q,"position",rows[i].Position); Add(q,"brand",rows[i].Brand); Add(q,"comm_group",rows[i].CommGroup); Add(q,"company",rows[i].Company); await q.ExecuteNonQueryAsync(token); } }
    private static async Task ReplaceEducationHistory(NpgsqlConnection c,NpgsqlTransaction t,long id,IReadOnlyList<EmployeeEducationItem> rows,CancellationToken token) { await Delete(c,t,"employee_education_history",id,token); for(var i=0;i<rows.Count;i++){ await using var q=new NpgsqlCommand("INSERT INTO public.employee_education_history(employee_id,display_order,education_level,institution_name,major_name,graduation_year) VALUES(@id,@order,@level,@institution,@major,@year)",c,t); q.Parameters.AddWithValue("id",id); q.Parameters.AddWithValue("order",i+1); Add(q,"level",rows[i].Level); Add(q,"institution",rows[i].Institution); Add(q,"major",rows[i].Major); Add(q,"year",rows[i].GraduationYear); await q.ExecuteNonQueryAsync(token); } }
    private static async Task ReplaceTrainingHistory(NpgsqlConnection c,NpgsqlTransaction t,long id,IReadOnlyList<EmployeeTrainingItem> rows,CancellationToken token) { await Delete(c,t,"employee_training_history",id,token); for(var i=0;i<rows.Count;i++){ await using var q=new NpgsqlCommand("INSERT INTO public.employee_training_history(employee_id,display_order,course_name,training_period,location_name,expense,certificate,exam_fee) VALUES(@id,@order,@course,@period,@location,@expense,@certificate,@exam)",c,t); q.Parameters.AddWithValue("id",id); q.Parameters.AddWithValue("order",i+1); Add(q,"course",rows[i].CourseName); Add(q,"period",rows[i].TrainingPeriod); Add(q,"location",rows[i].Location); q.Parameters.AddWithValue("expense",rows[i].Expense); Add(q,"certificate",rows[i].Certificate); q.Parameters.AddWithValue("exam",rows[i].ExamFee); await q.ExecuteNonQueryAsync(token); } }
    private static async Task Delete(NpgsqlConnection c,NpgsqlTransaction t,string table,long id,CancellationToken token){ await using var q=new NpgsqlCommand($"DELETE FROM public.{table} WHERE employee_id=@id",c,t); q.Parameters.AddWithValue("id",id); await q.ExecuteNonQueryAsync(token); }

    internal static List<string> SplitResponsibilityProvinces(string? value) =>
        (value ?? string.Empty)
            .Split([',', '|', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    internal static string JoinResponsibilityProvinces(IEnumerable<string>? values, string? fallback = null)
    {
        var normalized = (values ?? [])
            .SelectMany(SplitResponsibilityProvinces)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (normalized.Count == 0) normalized = SplitResponsibilityProvinces(fallback);
        return string.Join(", ", normalized);
    }

    internal static async Task ReplaceResponsibilityProvinces(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long employeeId,
        IEnumerable<string>? values, string? fallback, CancellationToken cancellationToken)
    {
        var names = SplitResponsibilityProvinces(JoinResponsibilityProvinces(values, fallback));
        await using (var delete = new NpgsqlCommand(
            "DELETE FROM public.employee_responsibility_provinces WHERE employee_id=@id", connection, transaction))
        {
            delete.Parameters.AddWithValue("id", employeeId);
            await delete.ExecuteNonQueryAsync(cancellationToken);
        }
        for (var index = 0; index < names.Count; index++)
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO public.employee_responsibility_provinces(employee_id, province_id, display_order)
                SELECT @id, master.id, @display_order
                FROM public.system_master_items master
                WHERE master.category_code='PROVINCE'
                  AND (lower(trim(master.name_th))=lower(trim(@name))
                    OR lower(trim(COALESCE(master.name_en,'')))=lower(trim(@name)))
                ORDER BY CASE WHEN lower(trim(master.name_th))=lower(trim(@name)) THEN 0 ELSE 1 END, master.id
                LIMIT 1
                ON CONFLICT (employee_id, province_id)
                DO UPDATE SET display_order=EXCLUDED.display_order
                """, connection, transaction);
            insert.Parameters.AddWithValue("id", employeeId);
            insert.Parameters.AddWithValue("name", names[index]);
            insert.Parameters.AddWithValue("display_order", index + 1);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task ApplyApprovedChange(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long employeeId,
        EmployeeFieldChangeDto change,
        CancellationToken cancellationToken)
    {
        var value = change.NewValue?.Trim() ?? string.Empty;
        if (TryGetReportingTypeId(change.FieldKey, out var reportingTypeId))
        {
            await SetReportingTo(connection, transaction, employeeId, reportingTypeId, value, cancellationToken);
            return;
        }
        if (change.FieldKey == "internal.residenceProvince")
        {
            await SetResidenceProvince(connection, transaction, employeeId, value, cancellationToken);
            return;
        }
        var accountingColumn = change.FieldKey switch
        {
            "accounting.bankName" => "bank_name",
            "accounting.bankBranch" => "bank_branch",
            "accounting.accountName" => "account_name",
            "accounting.accountNumber" => "account_number",
            "accounting.accountType" => "account_type",
            "accounting.promptPayId" => "promptpay_id",
            "accounting.socialSecurityNumber" => "social_security_number",
            "accounting.taxpayerIdentificationNumber" => "taxpayer_identification_number",
            "accounting.salaryAccountNumber" => "salary_account_number",
            _ => null
        };
        if (accountingColumn is not null)
        {
            var sql = $"""
                INSERT INTO public.employee_accounting_info(employee_id, {accountingColumn})
                VALUES(@id, @value)
                ON CONFLICT (employee_id)
                DO UPDATE SET {accountingColumn} = EXCLUDED.{accountingColumn}
                """;
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("id", employeeId);
            command.Parameters.Add("value", NpgsqlDbType.Text).Value =
                string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }
        if (change.FieldKey == "internal.responsibilityProvince")
        {
            value = JoinResponsibilityProvinces([], value);
            await using (var update = new NpgsqlCommand(
                "UPDATE public.employee_company_info SET responsibility_province=@value WHERE employee_id=@id",
                connection, transaction))
            {
                update.Parameters.AddWithValue("id", employeeId);
                update.Parameters.Add("value", NpgsqlDbType.Text).Value =
                    string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await ReplaceResponsibilityProvinces(connection, transaction, employeeId, [], value, cancellationToken);
            return;
        }
        var textSql = change.FieldKey switch
        {
            "profileImage" => "UPDATE public.employee_basic_info SET profile_image_data=@value WHERE employee_id=@id",
            "title" => "UPDATE public.employee_basic_info SET title=@value WHERE employee_id=@id",
            "firstName" => "UPDATE public.employee_basic_info SET first_name_th=@value WHERE employee_id=@id",
            "lastName" => "UPDATE public.employee_basic_info SET last_name_th=@value WHERE employee_id=@id",
            "thaiFullName" => "UPDATE public.employee_basic_info SET full_name_th=@value WHERE employee_id=@id",
            "englishFullName" => "UPDATE public.employee_basic_info SET full_name_en=@value WHERE employee_id=@id",
            "nickname" => "UPDATE public.employee_basic_info SET nickname=@value WHERE employee_id=@id",
            "lotusNotesEmail" => "UPDATE public.employee_basic_info SET email_alias=@value WHERE employee_id=@id",
            "email" => "UPDATE public.employee_basic_info SET email_address=@value WHERE employee_id=@id",
            "internal.email2" => "UPDATE public.employee_company_info SET email2=@value WHERE employee_id=@id",
            "personalMobile" => "UPDATE public.employee_basic_info SET personal_mobile=@value WHERE employee_id=@id",
            "homePhone" => "UPDATE public.employee_basic_info SET home_phone=@value WHERE employee_id=@id",
            "personal.nationalId" => "UPDATE public.employee_personal_info SET national_id=@value WHERE employee_id=@id",
            "personal.gender" => "UPDATE public.employee_personal_info SET gender=@value WHERE employee_id=@id",
            "personal.religion" => "UPDATE public.employee_personal_info SET religion=@value WHERE employee_id=@id",
            "personal.bloodType" => "UPDATE public.employee_personal_info SET blood_type=@value WHERE employee_id=@id",
            "personal.residenceProvince" => "UPDATE public.employee_personal_info SET residence_province=@value WHERE employee_id=@id",
            "personal.residenceDistrict" => "UPDATE public.employee_personal_info SET residence_district=@value WHERE employee_id=@id",
            "personal.residenceSubdistrict" => "UPDATE public.employee_personal_info SET residence_subdistrict=@value WHERE employee_id=@id",
            "personal.residencePostalCode" => "UPDATE public.employee_personal_info SET residence_postal_code=@value WHERE employee_id=@id",
            "personal.currentAddress" => "UPDATE public.employee_personal_info SET current_address=@value WHERE employee_id=@id",
            "personal.idCardAddress" => "UPDATE public.employee_personal_info SET id_card_address=@value WHERE employee_id=@id",
            "personal.idCardProvince" => "UPDATE public.employee_personal_info SET id_card_province=@value WHERE employee_id=@id",
            "personal.idCardDistrict" => "UPDATE public.employee_personal_info SET id_card_district=@value WHERE employee_id=@id",
            "personal.idCardSubdistrict" => "UPDATE public.employee_personal_info SET id_card_subdistrict=@value WHERE employee_id=@id",
            "personal.idCardPostalCode" => "UPDATE public.employee_personal_info SET id_card_postal_code=@value WHERE employee_id=@id",
            "personal.houseRegistrationAddress" => "UPDATE public.employee_personal_info SET house_registration_address=@value WHERE employee_id=@id",
            "personal.houseRegistrationProvince" => "UPDATE public.employee_personal_info SET house_registration_province=@value WHERE employee_id=@id",
            "personal.houseRegistrationDistrict" => "UPDATE public.employee_personal_info SET house_registration_district=@value WHERE employee_id=@id",
            "personal.houseRegistrationSubdistrict" => "UPDATE public.employee_personal_info SET house_registration_subdistrict=@value WHERE employee_id=@id",
            "personal.houseRegistrationPostalCode" => "UPDATE public.employee_personal_info SET house_registration_postal_code=@value WHERE employee_id=@id",
            "personal.emergencyContactName" => "UPDATE public.employee_personal_info SET emergency_contact_name=@value WHERE employee_id=@id",
            "personal.emergencyContactPhone" => "UPDATE public.employee_personal_info SET emergency_contact_phone=@value WHERE employee_id=@id",
            "personal.emergencyContactAddress" => "UPDATE public.employee_personal_info SET emergency_contact_address=@value WHERE employee_id=@id",
            "personal.emergencyContactProvince" => "UPDATE public.employee_personal_info SET emergency_contact_province=@value WHERE employee_id=@id",
            "personal.emergencyContactDistrict" => "UPDATE public.employee_personal_info SET emergency_contact_district=@value WHERE employee_id=@id",
            "personal.emergencyContactSubdistrict" => "UPDATE public.employee_personal_info SET emergency_contact_subdistrict=@value WHERE employee_id=@id",
            "personal.emergencyContactPostalCode" => "UPDATE public.employee_personal_info SET emergency_contact_postal_code=@value WHERE employee_id=@id",
            "internal.company" => "UPDATE public.employee_company_info SET company_name=@value WHERE employee_id=@id",
            "internal.businessUnit" => "UPDATE public.employee_company_info SET business_unit=@value WHERE employee_id=@id",
            "internal.division" => "UPDATE public.employee_company_info SET division=@value WHERE employee_id=@id",
            "internal.department" => "UPDATE public.employee_company_info SET department=@value WHERE employee_id=@id",
            "internal.section" => "UPDATE public.employee_company_info SET section_name=@value WHERE employee_id=@id",
            "internal.position" => "UPDATE public.employee_company_info SET position_name=@value WHERE employee_id=@id",
            "internal.jobCode" => "UPDATE public.employee_company_info SET job_code=@value WHERE employee_id=@id",
            "internal.supervisor" => "UPDATE public.employee_company_info SET supervisor_name=@value WHERE employee_id=@id",
            "internal.supervisorEmployeeId" => "UPDATE public.employee_company_info SET supervisor_employee_id=@value WHERE employee_id=@id",
            "internal.leaveApprover" => "UPDATE public.employee_company_info SET leave_approver_name=@value WHERE employee_id=@id",
            "internal.leaveApproverEmployeeId" => "UPDATE public.employee_company_info SET leave_approver_employee_id=@value WHERE employee_id=@id",
            "internal.functionalSupervisor" => "UPDATE public.employee_company_info SET functional_supervisor_name=@value WHERE employee_id=@id",
            "internal.buddy" => "UPDATE public.employee_company_info SET buddy_name=@value, buddy_employee_id=NULL WHERE employee_id=@id",
            "internal.buddyEmployeeId" => """
                UPDATE public.employee_company_info
                SET buddy_employee_id = NULLIF(@value, ''),
                    buddy_name = (SELECT b.full_name_th FROM public.employees e
                                  LEFT JOIN public.employee_basic_info b ON b.employee_id=e.id
                                  WHERE e.employee_code = NULLIF(@value, ''))
                WHERE employee_id=@id
                """,
            "internal.employmentType" => "UPDATE public.employee_company_info SET employment_type=@value WHERE employee_id=@id",
            "internal.workSchedule" => "UPDATE public.employee_company_info SET work_schedule=@value WHERE employee_id=@id",
            "internal.workLocation" => "UPDATE public.employee_company_info SET work_location=@value WHERE employee_id=@id",
            "internal.extension" => "UPDATE public.employee_company_info SET internal_extension=@value WHERE employee_id=@id",
            "internal.directPhone" => "UPDATE public.employee_company_info SET direct_phone=@value WHERE employee_id=@id",
            "internal.companyMobile" => "UPDATE public.employee_company_info SET company_mobile=@value WHERE employee_id=@id",
            "internal.macAddress" => "UPDATE public.employee_company_info SET mac_address=@value WHERE employee_id=@id",
            "internal.branchCode" => "UPDATE public.employee_company_info SET branch_code=@value WHERE employee_id=@id",
            "internal.branchName" => "UPDATE public.employee_company_info SET branch_name=@value WHERE employee_id=@id",
            "internal.checklistType" => "UPDATE public.employee_company_info SET checklist_type=@value WHERE employee_id=@id",
            "internal.productsResponsible" => "UPDATE public.employee_company_info SET products_responsible=@value WHERE employee_id=@id",
            "internal.workExperienceType" => "UPDATE public.employee_company_info SET work_experience_type=@value WHERE employee_id=@id",
            "family.maritalStatus" => "UPDATE public.employee_family_info SET marital_status=@value WHERE employee_id=@id",
            "family.spouseName" => "UPDATE public.employee_family_info SET spouse_name=@value WHERE employee_id=@id",
            "family.spouseNationalId" => "UPDATE public.employee_family_info SET spouse_national_id=@value WHERE employee_id=@id",
            "family.phone" => "UPDATE public.employee_family_info SET family_phone=@value WHERE employee_id=@id",
            "family.currentAddressMapUrl" => "UPDATE public.employee_family_info SET current_address_map_url=@value WHERE employee_id=@id",
            _ => null
        };

        if (textSql is not null)
        {
            await using var command = new NpgsqlCommand(textSql, connection, transaction);
            command.Parameters.AddWithValue("id", employeeId);
            command.Parameters.Add("value", NpgsqlDbType.Text).Value =
                string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        var typedSql = change.FieldKey switch
        {
            "personal.birthDate" => "UPDATE public.employee_personal_info SET birth_date=NULLIF(@value, '')::date WHERE employee_id=@id",
            "personal.idCardSameAsCurrent" => "UPDATE public.employee_personal_info SET id_card_same_as_current=NULLIF(@value, '')::boolean WHERE employee_id=@id",
            "personal.houseRegistrationSameAsCurrent" => """
                UPDATE public.employee_personal_info
                SET house_registration_same_as_current = @value::boolean,
                    house_registration_same_as_id_card = house_registration_same_as_id_card AND NOT @value::boolean
                WHERE employee_id = @id
                """,
            "personal.houseRegistrationSameAsIdCard" => """
                UPDATE public.employee_personal_info
                SET house_registration_same_as_id_card = @value::boolean,
                    house_registration_same_as_current = house_registration_same_as_current AND NOT @value::boolean
                WHERE employee_id = @id
                """,
            "internal.startDate" => "UPDATE public.employee_company_info SET start_date=NULLIF(@value, '')::date WHERE employee_id=@id",
            "internal.appointmentDate" => "UPDATE public.employee_company_info SET appointment_date=NULLIF(@value, '')::date WHERE employee_id=@id",
            "internal.providentFundStartDate" => "UPDATE public.employee_company_info SET provident_fund_start_date=NULLIF(@value, '')::date WHERE employee_id=@id",
            "internal.hasCompanyParking" => "UPDATE public.employee_company_info SET has_company_parking=NULLIF(@value, '')::boolean WHERE employee_id=@id",
            "internal.canTravelUpcountry" => "UPDATE public.employee_company_info SET can_travel_upcountry=NULLIF(@value, '')::boolean WHERE employee_id=@id",
            _ => null
        };
        if (typedSql is not null)
        {
            await using var command = new NpgsqlCommand(typedSql, connection, transaction);
            command.Parameters.AddWithValue("id", employeeId);
            command.Parameters.AddWithValue("value", value);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return;
        }

        if (change.FieldKey == "work.history")
        {
            await ReplaceWorkHistory(connection, transaction, employeeId,
                JsonSerializer.Deserialize<List<EmployeeWorkHistoryItem>>(value) ?? [], cancellationToken);
            return;
        }
        if (change.FieldKey == "education.history")
        {
            await ReplaceEducationHistory(connection, transaction, employeeId,
                JsonSerializer.Deserialize<List<EmployeeEducationItem>>(value) ?? [], cancellationToken);
            return;
        }
        if (change.FieldKey == "training.history")
        {
            await ReplaceTrainingHistory(connection, transaction, employeeId,
                JsonSerializer.Deserialize<List<EmployeeTrainingItem>>(value) ?? [], cancellationToken);
            return;
        }
        if (change.FieldKey == "documents.add")
            return;

        throw new InvalidOperationException($"Unsupported employee edit field: {change.FieldKey}");
    }

    private static async Task SetResidenceProvince(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long employeeId,
        string? province, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.employee_personal_info (employee_id, residence_province)
            VALUES (@id, @province)
            ON CONFLICT (employee_id) DO UPDATE SET
                residence_province = EXCLUDED.residence_province,
                residence_district = NULL,
                residence_subdistrict = NULL,
                residence_postal_code = NULL
            WHERE employee_personal_info.residence_province IS DISTINCT FROM EXCLUDED.residence_province
            """, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        Add(command, "province", province);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await SyncMatchingAddresses(connection, transaction, employeeId, cancellationToken);
    }

    private static async Task SyncMatchingAddresses(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long employeeId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE public.employee_personal_info
            SET id_card_address = CASE WHEN id_card_same_as_current THEN current_address ELSE id_card_address END,
                id_card_province = CASE WHEN id_card_same_as_current THEN residence_province ELSE id_card_province END,
                id_card_district = CASE WHEN id_card_same_as_current THEN residence_district ELSE id_card_district END,
                id_card_subdistrict = CASE WHEN id_card_same_as_current THEN residence_subdistrict ELSE id_card_subdistrict END,
                id_card_postal_code = CASE WHEN id_card_same_as_current THEN residence_postal_code ELSE id_card_postal_code END,
                house_registration_address = CASE
                    WHEN house_registration_same_as_current OR (house_registration_same_as_id_card AND id_card_same_as_current) THEN current_address
                    WHEN house_registration_same_as_id_card THEN id_card_address ELSE house_registration_address END,
                house_registration_province = CASE
                    WHEN house_registration_same_as_current OR (house_registration_same_as_id_card AND id_card_same_as_current) THEN residence_province
                    WHEN house_registration_same_as_id_card THEN id_card_province ELSE house_registration_province END,
                house_registration_district = CASE
                    WHEN house_registration_same_as_current OR (house_registration_same_as_id_card AND id_card_same_as_current) THEN residence_district
                    WHEN house_registration_same_as_id_card THEN id_card_district ELSE house_registration_district END,
                house_registration_subdistrict = CASE
                    WHEN house_registration_same_as_current OR (house_registration_same_as_id_card AND id_card_same_as_current) THEN residence_subdistrict
                    WHEN house_registration_same_as_id_card THEN id_card_subdistrict ELSE house_registration_subdistrict END,
                house_registration_postal_code = CASE
                    WHEN house_registration_same_as_current OR (house_registration_same_as_id_card AND id_card_same_as_current) THEN residence_postal_code
                    WHEN house_registration_same_as_id_card THEN id_card_postal_code ELSE house_registration_postal_code END
            WHERE employee_id = @id
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("id", employeeId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<string?> ResolveAuthenticatedEmployeeId(CancellationToken cancellationToken)
    {
        var directEmployeeId = User.FindFirst("employee_id")?.Value;
        if (!string.IsNullOrWhiteSpace(directEmployeeId))
            return directEmployeeId;

        var tenantId = User.FindFirst("tid")?.Value;
        var objectId = User.FindFirst("oid")?.Value;
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(objectId))
            return null;

        const string sql = """
            SELECT employee_id
            FROM public.microsoft_accounts
            WHERE tenant_id = @tenant_id
              AND entra_object_id = @object_id
              AND is_active = TRUE
            LIMIT 1
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant_id", tenantId);
        command.Parameters.AddWithValue("object_id", objectId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private async Task<bool> CanManagePersonalDocuments(
        string? authenticatedEmployeeId,
        CancellationToken cancellationToken) =>
        await HasEmployeeAction(authenticatedEmployeeId, "MANAGE_PERSONAL_DOCUMENTS", cancellationToken);

    private async Task<bool> HasEmployeeAction(
        string? authenticatedEmployeeId,
        string action,
        CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(authenticatedEmployeeId) &&
        await actionPermissionService.HasPermission(
            authenticatedEmployeeId, "EMPLOYEES", action, cancellationToken);

    private async Task<bool> CanViewPersonalDocuments(
        string? authenticatedEmployeeId,
        CancellationToken cancellationToken) =>
        await HasEmployeeAction(authenticatedEmployeeId, "VIEW_PERSONAL_DOCUMENTS", cancellationToken) ||
        await CanManagePersonalDocuments(authenticatedEmployeeId, cancellationToken);

    private async Task<string> ResolveEmployeeName(
        string employeeId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE(NULLIF(BTRIM(b.full_name_th), ''), e.employee_code)
            FROM public.employees e
            LEFT JOIN public.employee_basic_info b ON b.employee_id = e.id
            WHERE e.employee_code = @employee_id
            LIMIT 1
            """;
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("employee_id", employeeId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken) ?? employeeId;
    }

    private static async Task InsertEmployeeActivityHistory(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        int employeeId,
        string actionKey,
        string details,
        string entityType,
        long entityId,
        string actionBy,
        string actionByName,
        CancellationToken cancellationToken,
        IReadOnlyList<EmployeeFieldChangeDto>? changes = null)
    {
        const string sql = """
            INSERT INTO public.employee_activity_history
                (employee_id, action_key, details_text, changes_json, entity_type, entity_id,
                 action_by, action_by_name)
            VALUES
                (@employee_id, @action_key, @details, CAST(@changes AS jsonb), @entity_type, @entity_id,
                 @action_by, @action_by_name)
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("employee_id", employeeId);
        command.Parameters.AddWithValue("action_key", actionKey);
        command.Parameters.AddWithValue("details", details);
        command.Parameters.AddWithValue("changes", JsonSerializer.Serialize(changes ?? []));
        command.Parameters.AddWithValue("entity_type", entityType);
        command.Parameters.AddWithValue("entity_id", entityId);
        command.Parameters.AddWithValue("action_by", actionBy);
        command.Parameters.AddWithValue("action_by_name", actionByName);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static List<EmployeeFieldChangeDto> ReadFieldChanges(string json)
    {
        var changes = JsonSerializer.Deserialize<List<EmployeeFieldChangeDto>>(
            json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        for (var index = 0; index < changes.Count; index++)
        {
            if (string.Equals(changes[index].FieldKey, "internal.email2", StringComparison.OrdinalIgnoreCase))
                changes[index] = changes[index] with { FieldName = "Email" };
        }
        return changes;
    }

    private static IReadOnlyList<EmployeeFieldChangeDto> BuildDirectChanges(
        string section, Employee existing, Employee submitted)
    {
        var changes = new List<EmployeeFieldChangeDto>();
        void AddChange(string key, string name, object? oldValue, object? newValue)
        {
            var oldText = ActivityValue(oldValue);
            var newText = ActivityValue(newValue);
            if (!string.Equals(oldText, newText, StringComparison.Ordinal))
                changes.Add(new EmployeeFieldChangeDto(key, name, oldText, newText));
        }

        switch (section)
        {
            case "internal":
                AddChange("internal.lotusNotesEmail", "Lotus Notes Email", existing.LotusNotesEmail, submitted.LotusNotesEmail);
                AddChange("internal.email", "Email", existing.Email, submitted.Email);
                AddChange("internal.email2", "Email", existing.Email2, submitted.Email2);
                AddChange("internal.company", "บริษัท", existing.Company, submitted.Company);
                AddChange("internal.businessUnit", "Business Unit", existing.BusinessUnit, submitted.BusinessUnit);
                AddChange("internal.department", "แผนก", existing.Department, submitted.Department);
                AddChange("internal.position", "ตำแหน่ง", existing.Position, submitted.Position);
                AddChange("internal.supervisor", "หัวหน้างาน", existing.SupervisorName, submitted.SupervisorName);
                AddChange("internal.supervisorEmployeeId", "รหัสหัวหน้างาน", existing.SupervisorEmployeeId, submitted.SupervisorEmployeeId);
                AddChange("internal.leaveApprover", "Reporting To (Leave Approve)", existing.LeaveApproverName, submitted.LeaveApproverName);
                foreach (var assignment in submitted.ReportingToAssignments.Where(item => item.ReportingTypeCode != "LEAVE_APPROVE"))
                {
                    var oldCode = existing.ReportingToAssignments.FirstOrDefault(item => item.ReportingTypeId == assignment.ReportingTypeId)?.ApproverEmployeeCode;
                    AddChange($"internal.reportingTo.{assignment.ReportingTypeId}", assignment.ReportingTypeName,
                        oldCode, assignment.ApproverEmployeeCode);
                }
                AddChange("internal.buddy", "Buddy", existing.BuddyName, submitted.BuddyName);
                AddChange("internal.buddyEmployeeId", "รหัส Buddy", existing.BuddyEmployeeId ?? string.Empty, submitted.BuddyEmployeeId ?? string.Empty);
                AddChange("internal.workSchedule", "เวลาทำงานในโปรแกรมดึงเวลาทำงาน", existing.WorkSchedule, submitted.WorkSchedule);
                AddChange("internal.extension", "Ext. ภายใน", existing.InternalExtension, submitted.InternalExtension);
                AddChange("internal.directPhone", "เบอร์โทรสายตรง", existing.DirectPhone, submitted.DirectPhone);
                AddChange("internal.companyMobile", "เบอร์มือถือบริษัท", existing.CompanyMobile, submitted.CompanyMobile);
                AddChange("internal.branchName", "ชื่อสาขา", existing.BranchName, submitted.BranchName);
                AddChange("personal.residenceProvince", "Province of Residence (จังหวัดที่อาศัยอยู่)", existing.ResidenceProvince, submitted.ResidenceProvince);
                AddChange("internal.responsibilityProvince", "Province of Responsibility", JoinResponsibilityProvinces(existing.ResponsibilityProvinces, existing.ResponsibilityProvince), JoinResponsibilityProvinces(submitted.ResponsibilityProvinces, submitted.ResponsibilityProvince));
                AddChange("internal.checklistType", "ประเภท Checklist", existing.ChecklistType, submitted.ChecklistType);
                AddChange("internal.productsResponsible", "สินค้าที่ให้ขาย", existing.ProductsResponsible, submitted.ProductsResponsible);
                AddChange("internal.employmentType", "ประเภทพนักงาน", existing.EmploymentType, submitted.EmploymentType);
                AddChange("internal.startDate", "วันที่เริ่มงาน", existing.StartDate, submitted.StartDate);
                AddChange("internal.workExperienceType", "ประสบการณ์การทำงาน", existing.WorkExperienceType, submitted.WorkExperienceType);
                AddChange("internal.hasCompanyParking", "บริษัทมีที่จอดรถให้", existing.HasCompanyParking, submitted.HasCompanyParking);
                AddChange("internal.canTravelUpcountry", "สามารถเดินทางไปต่างจังหวัดได้", existing.CanTravelUpcountry, submitted.CanTravelUpcountry);
                AddChange("internal.employeeStatus", "สถานะพนักงาน", existing.EmployeeStatus, submitted.EmployeeStatus);
                AddChange("internal.lastWorkingDate", "วันสุดท้ายที่ปฏิบัตงาน", existing.LastWorkingDate, submitted.LastWorkingDate);
                AddChange("internal.excludeAttendance", "ไม่ต้องคำนวณการมาทำงาน", existing.ExcludeAttendanceCalculation, submitted.ExcludeAttendanceCalculation);
                break;
            case "accounting":
                AddChange("accounting.bankName", "ธนาคาร", existing.BankName, submitted.BankName);
                AddChange("accounting.bankBranch", "สาขาธนาคาร", existing.BankBranch, submitted.BankBranch);
                AddChange("accounting.accountName", "ชื่อบัญชี", existing.BankAccountName, submitted.BankAccountName);
                AddChange("accounting.accountNumber", "เลขที่บัญชี", existing.BankAccountNumber, submitted.BankAccountNumber);
                AddChange("accounting.accountType", "ประเภทบัญชี", existing.BankAccountType, submitted.BankAccountType);
                AddChange("accounting.promptPayId", "PromptPay", existing.PromptPayId, submitted.PromptPayId);
                AddChange("accounting.socialSecurityNumber", "เลขที่บัตรประกันสังคม", existing.SocialSecurityNumber, submitted.SocialSecurityNumber);
                AddChange("accounting.taxpayerIdentificationNumber", "เลขประจำตัวผู้เสียภาษี", existing.TaxpayerIdentificationNumber, submitted.TaxpayerIdentificationNumber);
                AddChange("accounting.salaryAccountNumber", "เลขที่บัญชีรับเงินเดือน", existing.SalaryAccountNumber, submitted.SalaryAccountNumber);
                if (submitted.SavingsLotteryNumber is not null)
                    AddChange("accounting.savingsLotteryNumber", "เลขสลากออมสิน", existing.SavingsLotteryNumber, submitted.SavingsLotteryNumber);
                break;
            case "work":
                AddChange("work.history", "รายการประวัติการทำงาน",
                    JsonSerializer.Serialize(existing.WorkHistory ?? []),
                    JsonSerializer.Serialize(submitted.WorkHistory ?? []));
                break;
            case "education":
                AddChange("education.history", "รายการประวัติการศึกษา",
                    JsonSerializer.Serialize(existing.EducationHistory ?? []),
                    JsonSerializer.Serialize(submitted.EducationHistory ?? []));
                break;
            case "training":
                AddChange("training.history", "รายการประวัติการอบรม & สัมมนา",
                    JsonSerializer.Serialize(existing.TrainingHistory ?? []),
                    JsonSerializer.Serialize(submitted.TrainingHistory ?? []));
                break;
        }

        return changes;
    }

    private static string ActivityValue(object? value) => value switch
    {
        null => string.Empty,
        DateOnly date when date == default => string.Empty,
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        bool boolean => boolean ? "true" : "false",
        _ => value.ToString()?.Trim() ?? string.Empty
    };

    private static string? ValidatePersonalDocuments(
        IReadOnlyList<EmployeePersonalDocumentUploadDto>? attachments)
    {
        if (attachments is null || attachments.Count == 0)
            return "กรุณาเลือกเอกสารอย่างน้อย 1 ไฟล์";
        if (attachments.Count > 10)
            return "เพิ่มเอกสารได้ไม่เกิน 10 ไฟล์ต่อครั้ง";

        const int maxFileSize = 10 * 1024 * 1024;
        foreach (var attachment in attachments)
        {
            var extension = Path.GetExtension(Path.GetFileName(attachment.FileName)).ToLowerInvariant();
            if (extension is not (".pdf" or ".jpg" or ".jpeg" or ".png"))
                return "รองรับเฉพาะไฟล์ PDF, JPG และ PNG";
            if (attachment.Content is null || attachment.Content.Length == 0)
                return $"ไฟล์ {attachment.FileName} ไม่มีข้อมูล";
            if (attachment.Content.Length > maxFileSize)
                return $"ไฟล์ {attachment.FileName} มีขนาดเกิน 10 MB";
        }
        return null;
    }

    private static string NormalizePersonalDocumentContentType(
        EmployeePersonalDocumentUploadDto attachment) =>
        Path.GetExtension(Path.GetFileName(attachment.FileName)).ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            _ => "image/jpeg"
        };

    private sealed class EmployeeChangeHistoryBuilder(
        long requestId,
        string requestNo,
        string status,
        string requestReason,
        string requestedBy,
        string requestedByName,
        DateTimeOffset requestedAt,
        string? reviewedBy,
        string? reviewedByName,
        DateTimeOffset? reviewedAt,
        string? reviewRemark,
        IReadOnlyList<EmployeeFieldChangeDto> changes)
    {
        public long RequestId { get; } = requestId;
        public List<EmployeeChangeHistoryActionDto> Actions { get; } = [];

        public EmployeeChangeHistoryDto ToDto() => new(
            RequestId, requestNo, status, requestReason,
            requestedBy, requestedByName, requestedAt,
            reviewedBy, reviewedByName, reviewedAt, reviewRemark,
            changes, Actions);
    }

    private static bool IsValidProfileImage(string value) => string.IsNullOrWhiteSpace(value) || (value.StartsWith("data:image/",StringComparison.OrdinalIgnoreCase) && value.Length<=3_000_000);
    private static string S(NpgsqlDataReader r,int i,string fallback="") => r.IsDBNull(i)?fallback:r.GetString(i);
    private static DateOnly? D(NpgsqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetFieldValue<DateOnly>(i);
    private static bool? B(NpgsqlDataReader r,int i)=>r.IsDBNull(i)?null:r.GetBoolean(i);
    private static int I(NpgsqlDataReader r,int i)=>r.IsDBNull(i)?0:r.GetInt32(i);
    private static decimal M(NpgsqlDataReader r,int i)=>r.IsDBNull(i)?0:r.GetDecimal(i);
    private static void Add(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Text).Value =
            string.IsNullOrWhiteSpace(value) ? DBNull.Value : value;

    private static void AddDate(NpgsqlCommand command, string name, DateOnly? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Date).Value =
            value.HasValue ? value.Value : DBNull.Value;

    private static void AddBoolean(NpgsqlCommand command, string name, bool? value) =>
        command.Parameters.Add(name, NpgsqlDbType.Boolean).Value =
            value.HasValue ? value.Value : DBNull.Value;
}
