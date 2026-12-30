using HrProject.Shared.Models;

namespace HrProject.Client.Services;

internal static class PreEmployeeTitleSelection
{
    internal static void SetTitle(Employee employee, string title)
    {
        employee.Title = title;
        employee.Gender = title.Trim() switch
        {
            "นาย" => "ชาย",
            "นาง" or "นางสาว" => "หญิง",
            _ => employee.Gender
        };
    }
}
