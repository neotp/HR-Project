namespace HrProject.AttendanceWorker;

public sealed class DahuaAttendanceOptions
{
    public string BaseUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string ServerCertificateSha256 { get; set; } = string.Empty;
    public int PageSize { get; set; } = 50;
    public int LookbackDays { get; set; } = 3;
}
