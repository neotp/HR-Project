using System.Net.Mail;
using HrProject.Shared.Models;

namespace HrProject.Client.Services;

internal static class PreEmployeeLotusNotesEmail
{
    internal static void SetEmail(Employee employee, string email)
    {
        var updateNotes = CanUpdateNotes(employee);
        employee.Email2 = email;
        if (updateNotes)
            employee.LotusNotesEmail = Create(email, employee.EnglishFullName);
    }

    internal static void SetEnglishFullName(Employee employee, string? fullName)
    {
        var updateNotes = CanUpdateNotes(employee);
        employee.EnglishFullName = fullName ?? string.Empty;
        if (updateNotes)
            employee.LotusNotesEmail = Create(employee.Email2, fullName);
    }

    private static bool CanUpdateNotes(Employee employee) =>
        string.IsNullOrWhiteSpace(employee.LotusNotesEmail) ||
        string.Equals(employee.LotusNotesEmail.Trim(), Create(employee.Email2, employee.EnglishFullName),
            StringComparison.OrdinalIgnoreCase);

    private static string Create(string? email, string? englishFullName)
    {
        var address = email?.Trim();
        if (!MailAddress.TryCreate(address, out var parsed) ||
            !string.Equals(address, parsed.Address, StringComparison.OrdinalIgnoreCase))
            return string.Empty;

        var nameParts = (englishFullName ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return nameParts.Length > 1
            ? $"{parsed.User} {string.Join(' ', nameParts.Skip(1))}"
            : string.Empty;
    }
}
