using System.Net.Mail;

namespace HrProject.Shared.Models;

public static class PreEmployeeEmailRules
{
    public static bool IsRequired(string? company) =>
        string.Equals(company?.Trim(), "SiS", StringComparison.OrdinalIgnoreCase);

    public static string? Validate(string? company, string? email, string? loginEmail)
    {
        if (!IsRequired(company)) return null;

        return ValidateAddress(email, "Email") ?? ValidateAddress(loginEmail, "Email 1 (ใช้ Microsoft Login)");
    }

    private static string? ValidateAddress(string? email, string label)
    {
        var address = email?.Trim();
        if (string.IsNullOrEmpty(address)) return $"กรุณากรอก {label} สำหรับบริษัท SiS";

        return MailAddress.TryCreate(address, out var parsed) && parsed.Address == address
            ? null
            : $"กรุณากรอก {label} สำหรับบริษัท SiS ให้ถูกต้อง";
    }
}
