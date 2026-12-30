namespace HrProject.Client.Services;

internal static class LeaveMedicalCertificate
{
    public static bool AppliesTo(string? leaveTypeCode, string? leaveTypeName = null) =>
        string.IsNullOrWhiteSpace(leaveTypeCode)
            ? string.Equals(leaveTypeName?.Trim(), "ลาป่วย", StringComparison.Ordinal)
            : string.Equals(leaveTypeCode, "SICK", StringComparison.OrdinalIgnoreCase);

    public static string Text(bool? hasCertificate) => hasCertificate switch
    {
        true => "มีใบรับรองแพทย์",
        false => "ไม่มีใบรับรองแพทย์",
        null => "ไม่ระบุ"
    };
}
