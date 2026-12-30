using System.Globalization;
using System.Net;
using System.Net.Mail;
using Npgsql;

namespace HrProject.Api.Services;

internal sealed class DailyLeaveEmailWorker(
    NpgsqlDataSource dataSource,
    PageAccessService pageAccessService,
    MicrosoftGraphMailService mailService,
    IConfiguration configuration,
    ILogger<DailyLeaveEmailWorker> logger) : BackgroundService
{
    private const string SummaryKind = "SUMMARY";
    private const string PendingKind = "PENDING";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = configuration.GetSection("DailyLeaveEmail");
        if (!options.GetValue<bool>("Enabled"))
        {
            logger.LogInformation("Daily leave email worker is disabled");
            return;
        }

        var summaryEnabled = options.GetValue<bool>("SummaryEnabled");
        var summaryRecipient = options["SummaryRecipientEmail"]?.Trim() ?? string.Empty;
        var summaryTime = default(TimeOnly);
        if (!TryAddress(options["SenderEmail"], out var senderEmail) ||
            !TryAddress(options["MailboxEmail"] ?? senderEmail, out var mailboxEmail) ||
            !TimeOnly.TryParseExact(options["PendingTime"] ?? "18:00", "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var pendingTime) ||
            (summaryEnabled && (!TryAddress(summaryRecipient, out _) ||
                !TimeOnly.TryParseExact(options["SummaryTime"] ?? "08:30", "HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out summaryTime) || summaryTime >= pendingTime)) ||
            !Uri.TryCreate(configuration["Application:ClientBaseUrl"], UriKind.Absolute, out var clientUrl) ||
            clientUrl.Scheme is not ("http" or "https"))
        {
            logger.LogError("Daily leave email configuration is invalid");
            return;
        }

        var sender = (Mailbox: mailboxEmail, Address: senderEmail);
        var clientBaseUrl = clientUrl.AbsoluteUri.TrimEnd('/');
        var allDocumentsUrl = clientBaseUrl + "/leave/all-documents";
        var pendingUrl = clientBaseUrl + "/leave/pending";
        logger.LogInformation("Pending leave reminders enabled via Microsoft Graph at {PendingTime} Bangkok time", pendingTime);
        if (summaryEnabled)
            logger.LogInformation("Daily leave summary enabled via Microsoft Graph at {SummaryTime} Bangkok time", summaryTime);
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById("SE Asia Standard Time");
        DateOnly? lastSummary = null;
        DateOnly? lastPending = null;
        DateOnly? lastSummaryScheduleLogDate = null;
        string? lastSummaryScheduleState = null;
        (DateOnly Date, bool IsWorkingDay)? lastSummaryCalendarCheck = null;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, timeZone);
            var date = DateOnly.FromDateTime(now.DateTime);
            var time = TimeOnly.FromDateTime(now.DateTime);
            try
            {
                var summaryDue = summaryEnabled && time >= summaryTime && time < pendingTime && lastSummary != date;
                var pendingDue = time >= pendingTime && lastPending != date;
                var summaryState = !summaryEnabled ? "disabled" :
                    lastSummary == date ? "processed" :
                    time < summaryTime ? "before-window" :
                    time >= pendingTime ? "window-closed" : "due";
                if (lastSummaryScheduleLogDate != date || lastSummaryScheduleState != summaryState)
                {
                    logger.LogInformation(
                        "Daily leave summary schedule {ScheduleState} for {ReportDate} at {BangkokTime} Bangkok time, window {SummaryTime}–{PendingTime}, due {SummaryDue}",
                        summaryState, date, time, summaryTime, pendingTime, summaryDue);
                    lastSummaryScheduleLogDate = date;
                    lastSummaryScheduleState = summaryState;
                }
                if (!summaryDue && !pendingDue)
                    continue;

                var isWorkingDay = await IsWorkingDay(date, stoppingToken);
                if (summaryDue && lastSummaryCalendarCheck != (date, isWorkingDay))
                {
                    logger.LogInformation("Daily leave summary calendar check for {ReportDate}: working day {IsWorkingDay}",
                        date, isWorkingDay);
                    lastSummaryCalendarCheck = (date, isWorkingDay);
                }
                if (!isWorkingDay)
                    continue;

                if (summaryDue)
                {
                    await SendSummary(date, sender, summaryRecipient, allDocumentsUrl, stoppingToken);
                    lastSummary = date;
                }
                if (pendingDue && await SendReminders(date, sender, pendingUrl, stoppingToken))
                {
                    lastPending = date;
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Daily leave email cycle failed for {ReportDate}", date);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task<bool> IsWorkingDay(DateOnly date, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT public.is_working_day(@date)");
        command.Parameters.AddWithValue("date", date);
        return await command.ExecuteScalarAsync(cancellationToken) is true;
    }

    private async Task SendSummary(
        DateOnly date, (string Mailbox, string Address) sender, string recipient, string allDocumentsUrl,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT COALESCE(employee_name.english_name, document.creator_name) AS display_name,
                   document.creator_department, document.start_time, document.leave_hours,
                   document.id, document.document_no,
                   COALESCE(NULLIF(BTRIM(supervisor_basic.full_name_en), ''),
                            NULLIF(CONCAT_WS(' ', NULLIF(BTRIM(supervisor_basic.first_name_en), ''),
                                                 NULLIF(BTRIM(supervisor_basic.last_name_en), '')), ''),
                            NULLIF(BTRIM(company.supervisor_name), ''),
                            NULLIF(BTRIM(supervisor_basic.full_name_th), ''),
                            NULLIF(BTRIM(CONCAT_WS(' ', supervisor_basic.first_name_th, supervisor_basic.last_name_th)), ''),
                            '-') AS supervisor_name
            FROM public.leave_documents document
            JOIN public.employees employee ON employee.employee_code = document.creator_employee_id AND employee.is_active
            LEFT JOIN public.employee_basic_info basic ON basic.employee_id = employee.id
            LEFT JOIN public.employee_company_info company ON company.employee_id = employee.id
            LEFT JOIN public.employees supervisor ON supervisor.employee_code = company.supervisor_employee_id
            LEFT JOIN public.employee_basic_info supervisor_basic ON supervisor_basic.employee_id = supervisor.id
            CROSS JOIN LATERAL (
                SELECT COALESCE(
                           NULLIF(BTRIM(basic.full_name_en), ''),
                           NULLIF(CONCAT_WS(' ', NULLIF(BTRIM(basic.first_name_en), ''),
                                                NULLIF(BTRIM(basic.last_name_en), '')), '')
                       ) AS english_name
            ) employee_name
            WHERE document.leave_date = @date AND document.status IN ('APPROVED', 'EDIT_REQUESTED', 'CANCEL_REQUESTED')
            ORDER BY employee_name.english_name IS NULL,
                     LOWER(COALESCE(employee_name.english_name, document.creator_name)) COLLATE "C",
                     document.start_time, document.id
            """;
        logger.LogInformation("Daily leave summary loading leave documents for {ReportDate}", date);
        var rows = new List<string>();
        await using (var command = dataSource.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("date", date);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = WebUtility.HtmlEncode(reader.GetString(0));
                var department = WebUtility.HtmlEncode(reader.GetString(1));
                var start = reader.GetFieldValue<TimeOnly>(2).ToString("HH:mm", CultureInfo.InvariantCulture);
                var hours = reader.GetDecimal(3).ToString("0.##", CultureInfo.InvariantCulture);
                var documentId = reader.GetInt64(4);
                var documentNo = WebUtility.HtmlEncode(reader.GetString(5));
                var supervisor = WebUtility.HtmlEncode(reader.GetString(6));
                var documentUrl = WebUtility.HtmlEncode($"{allDocumentsUrl}?documentId={documentId.ToString(CultureInfo.InvariantCulture)}");
                rows.Add($"""
                    <tr><td>{name}</td><td>{department}</td><td>{supervisor}</td><td>{start}</td><td>{hours} ชม.</td>
                    <td align="center"><a href="{documentUrl}" title="เปิดใบลา {documentNo}" aria-label="เปิดใบลา {documentNo}">&#128196;</a></td></tr>
                    """);
            }
        }

        logger.LogInformation("Daily leave summary found {DocumentCount} leave documents for {ReportDate}", rows.Count, date);
        var body = rows.Count == 0 ? null : $"""
            <h2>สรุปพนักงานลาประจำวันที่ {DateText(date)}</h2>
            <table cellpadding="8" cellspacing="0" border="1">
              <thead><tr><th>ชื่อ</th><th>แผนก</th><th>หัวหน้า</th><th>เวลาเริ่มลา</th><th>จำนวนชั่วโมง</th><th>เอกสาร</th></tr></thead>
              <tbody>{string.Concat(rows)}</tbody>
            </table>
            """;
        await ProcessOnce(date, SummaryKind, "everyone", sender, recipient,
            $"สรุปพนักงานลาประจำวันที่ {DateText(date)}", body, cancellationToken);
    }

    private async Task<bool> SendReminders(
        DateOnly date, (string Mailbox, string Address) sender, string pendingUrl, CancellationToken cancellationToken)
    {
        const string sql = $"""
            WITH {PendingLeaveApproverSql.Directory}, assigned AS
            (
                SELECT {PendingLeaveApproverSql.EmployeeCode} AS employee_code,
                       COALESCE(pending_stored.email, pending_reporting.email) AS email,
                       d.id, d.document_no, d.leave_date, d.start_time, d.leave_hours, d.creator_department,
                       COALESCE(NULLIF(BTRIM(creator_basic.full_name_en), ''),
                                NULLIF(CONCAT_WS(' ', NULLIF(BTRIM(creator_basic.first_name_en), ''),
                                                      NULLIF(BTRIM(creator_basic.last_name_en), '')), ''),
                                d.creator_name) AS creator_name
                FROM public.leave_documents d
                LEFT JOIN public.employees creator
                    ON creator.employee_code = d.creator_employee_id AND creator.is_active
                LEFT JOIN public.employee_basic_info creator_basic ON creator_basic.employee_id = creator.id
                LEFT JOIN public.employee_company_info creator_company ON creator_company.employee_id = creator.id
                {PendingLeaveApproverSql.Joins}
                WHERE d.status = 'PENDING_APPROVAL'
            )
            SELECT a.employee_code, a.email, a.id, a.document_no, a.leave_date, a.start_time,
                   a.leave_hours, a.creator_department, a.creator_name
            FROM assigned a
            WHERE a.email IS NOT NULL AND NOT EXISTS
            (
                SELECT 1 FROM public.daily_leave_email_history h
                WHERE h.report_date = @date AND h.notification_kind = 'PENDING'
                  AND h.recipient_key = LOWER(a.email)
            )
            ORDER BY a.leave_date, a.start_time, a.id
            """;
        var assignments = new List<(string Email, PendingLeaveDocument Document)>();
        await using (var command = dataSource.CreateCommand(sql))
        {
            command.Parameters.AddWithValue("date", date);
            command.Parameters.AddWithValue("include_pending_approver", true);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                assignments.Add((reader.GetString(1), new PendingLeaveDocument(
                    reader.GetString(0), reader.GetInt64(2), reader.GetString(3), reader.GetFieldValue<DateOnly>(4),
                    reader.GetFieldValue<TimeOnly>(5), reader.GetDecimal(6), reader.GetString(7), reader.GetString(8))));
        }
        var recipients = new Dictionary<string, List<PendingLeaveDocument>>(StringComparer.OrdinalIgnoreCase);
        foreach (var approver in assignments.GroupBy(assignment => (assignment.Document.ApproverEmployeeId, assignment.Email)))
        {
            if (!TryAddress(approver.Key.Email, out var email) ||
                !await pageAccessService.HasAccess(approver.Key.ApproverEmployeeId, "LEAVE_PENDING", cancellationToken))
                continue;

            if (!recipients.TryGetValue(email, out var documents))
                recipients[email] = documents = [];
            documents.AddRange(approver.Select(assignment => assignment.Document));
        }

        var complete = true;
        foreach (var (email, documents) in recipients)
        {
            try
            {
                await ProcessOnce(date, PendingKind, email.ToLowerInvariant(), sender, email,
                    $"แจ้งเตือนใบลารออนุมัติ {documents.Count} รายการ",
                    BuildPendingReminderBody(date, pendingUrl, documents), cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                complete = false;
                logger.LogWarning(exception, "A pending leave email could not be sent for {ReportDate}", date);
            }
        }
        return complete;
    }

    private static string BuildPendingReminderBody(
        DateOnly date, string pendingUrl, IReadOnlyCollection<PendingLeaveDocument> documents)
    {
        var rows = documents.Select(document =>
        {
            var documentNo = WebUtility.HtmlEncode(document.DocumentNo);
            var documentUrl = WebUtility.HtmlEncode($"{pendingUrl}?documentId={document.Id.ToString(CultureInfo.InvariantCulture)}");
            var start = document.StartTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            var hours = document.Hours.ToString("0.##", CultureInfo.InvariantCulture);
            return $"""
                <tr><td>{WebUtility.HtmlEncode(document.Name)}</td><td>{WebUtility.HtmlEncode(document.Department)}</td>
                <td>{DateText(document.LeaveDate)}</td><td>{start}</td><td>{hours} ชม.</td>
                <td align="center"><a href="{documentUrl}" title="เปิดใบลา {documentNo}" aria-label="เปิดใบลา {documentNo}">&#128196;</a></td></tr>
                """;
        });
        var approverQuery = string.Join("&", documents.Select(document => document.ApproverEmployeeId)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(code => $"approverEmployeeId={Uri.EscapeDataString(code)}"));
        var filteredPendingUrl = WebUtility.HtmlEncode($"{pendingUrl}?{approverQuery}");
        return $"""
            <h2>ใบลารออนุมัติ</h2>
            <p>ณ วันที่ {DateText(date)} คุณมีใบลารออนุมัติ {documents.Count} รายการ</p>
            <table cellpadding="8" cellspacing="0" border="1">
              <thead><tr><th>ชื่อ</th><th>แผนก</th><th>วันที่ลา</th><th>เวลาเริ่มลา</th><th>จำนวนชั่วโมง</th><th>เอกสาร</th></tr></thead>
              <tbody>{string.Concat(rows)}</tbody>
            </table>
            <p><a href="{filteredPendingUrl}">เปิดรายการเอกสารรออนุมัติใน HRM</a></p>
            """;
    }

    private sealed record PendingLeaveDocument(
        string ApproverEmployeeId, long Id, string DocumentNo, DateOnly LeaveDate, TimeOnly StartTime,
        decimal Hours, string Department, string Name);

    private async Task ProcessOnce(DateOnly date, string kind, string key,
        (string Mailbox, string Address) sender, string recipient,
        string subject, string? body, CancellationToken cancellationToken)
    {
        var isSummary = kind == SummaryKind;
        if (isSummary)
            logger.LogInformation("Daily leave summary checking send history for {ReportDate}", date);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("""
            INSERT INTO public.daily_leave_email_history (report_date, notification_kind, recipient_key)
            VALUES (@date, @kind, @key) ON CONFLICT DO NOTHING
            """, connection, transaction);
        command.Parameters.AddWithValue("date", date);
        command.Parameters.AddWithValue("kind", kind);
        command.Parameters.AddWithValue("key", key);
        var inserted = await command.ExecuteNonQueryAsync(cancellationToken) == 1;
        if (isSummary && !inserted)
            logger.LogInformation("Daily leave summary skipped for {ReportDate}: a history record already exists", date);
        else if (isSummary && body is null)
            logger.LogInformation("Daily leave summary skipped for {ReportDate}: no matching leave documents", date);
        if (inserted && body is not null)
        {
            if (isSummary)
                logger.LogInformation("Daily leave summary calling Microsoft Graph for {ReportDate}", date);
            await mailService.SendFromAsync(sender.Mailbox, sender.Address, recipient, subject, body, cancellationToken);
            if (isSummary)
                logger.LogInformation("Daily leave summary accepted by Microsoft Graph for {ReportDate}; committing send history", date);
        }
        await transaction.CommitAsync(cancellationToken);
        if (inserted && body is not null)
            logger.LogInformation("Microsoft Graph accepted daily leave email {NotificationKind} for {ReportDate}", kind, date);
    }

    private static bool TryAddress(string? value, out string address)
    {
        address = value?.Trim() ?? string.Empty;
        return MailAddress.TryCreate(address, out var parsed) &&
               string.Equals(address, parsed.Address, StringComparison.OrdinalIgnoreCase);
    }

    private static string DateText(DateOnly date) => date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);

}
