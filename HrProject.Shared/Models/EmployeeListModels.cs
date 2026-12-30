namespace HrProject.Shared.Models;

public sealed record EmployeeListFilterRequest(
    int Page = 1,
    int PageSize = 10,
    string EmployeeCode = "",
    string BusinessUnit = "",
    string Department = "",
    string Position = "",
    string InternalExtension = "",
    string ResponsibilityProvince = "",
    string ProductBusinessUnit = "",
    string Brand = "",
    string CommGroup = "",
    string Keyword = "",
    string SupervisorName = "",
    IReadOnlyCollection<string>? BusinessUnits = null,
    IReadOnlyCollection<string>? Departments = null,
    IReadOnlyCollection<string>? Positions = null,
    IReadOnlyCollection<string>? ResponsibilityProvinces = null,
    IReadOnlyCollection<string>? ProductBusinessUnits = null,
    IReadOnlyCollection<string>? Brands = null,
    IReadOnlyCollection<string>? CommGroups = null,
    string SupervisorEmployeeCode = "",
    IReadOnlyCollection<string>? Companies = null);

public sealed record EmployeeListItemDto(
    int Id,
    string EmployeeCode,
    string FullName,
    string InternalExtension,
    DateOnly StartDate,
    string ResponsibilityProvince,
    string Brand,
    string CommGroup,
    IReadOnlyList<string> BrandNames,
    IReadOnlyList<string> CommGroupNames);

public sealed record EmployeePagedResult(
    IReadOnlyList<EmployeeListItemDto> Items,
    int TotalItems,
    int Page,
    int PageSize);

public sealed record EmployeeListFilterOptions(
    IReadOnlyList<string> BusinessUnits,
    IReadOnlyList<string> Departments,
    IReadOnlyList<string> Positions,
    IReadOnlyList<string> ResponsibilityProvinces,
    IReadOnlyList<string> ProductBusinessUnits,
    IReadOnlyList<string> Brands,
    IReadOnlyList<string> CommGroups)
{
    public IReadOnlyList<string> Companies { get; init; } = [];
}
