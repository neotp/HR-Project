namespace HrProject.Api.Services;

internal static class AttendanceResultEmail
{
    internal static string DescribeChange(
        DateOnly workDate, string statusBefore, int lateBefore, int missingBefore,
        string statusAfter, int lateAfter, int missingAfter)
    {
        var before = DescribeStatus(statusBefore, lateBefore, missingBefore);
        var after = DescribeStatus(statusAfter, lateAfter, missingAfter);
        return $"วันที่ทำงาน {workDate:dd/MM/yyyy}\nก่อนตรวจ {before}\nผลหลังตรวจ {after}";
    }

    private static string DescribeStatus(string status, int lateMinutes, int missingMinutes)
    {
        var details = new List<string>(2);
        if (lateMinutes > 0) details.Add($"มาสาย {lateMinutes:N0} นาที");
        if (missingMinutes > 0) details.Add($"ขาดงาน {missingMinutes:N0} นาที");
        if (details.Count > 0) return string.Join(", ", details);

        return status switch
        {
            "PRESENT" => "มาปกติ",
            "LATE" => "มาสาย",
            "ABSENT" => "ขาดงาน",
            "LEAVE" => "ลา",
            "IN_PROGRESS" => "อยู่ระหว่างวันทำงาน",
            _ => status
        };
    }
}
