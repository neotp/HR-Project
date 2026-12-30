using HrProject.Shared.Models;

namespace HrProject.Client.Services;

public sealed class ListReturnState
{
    public (string EmployeeId, EmployeeListFilterRequest Criteria, string EmployeeLabel, string SupervisorLabel)? Employees { get; set; }
    public (string EmployeeId, string SearchText, IReadOnlyCollection<string> Statuses, int Page, int PageSize)? PreEmployees { get; set; }
    public ResignedEmployeeListState? ResignedEmployees { get; set; }
}

public sealed record ResignedEmployeeListState(
    string EmployeeId,
    string SearchText,
    IReadOnlyCollection<string> Positions,
    IReadOnlyCollection<string> Departments,
    int? ResignationYear,
    DateOnly? ResignationFrom,
    DateOnly? ResignationTo,
    int Page,
    int PageSize);
