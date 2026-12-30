using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text;
using System.Text.Json;

namespace HrProject.Api.Services;

public sealed class MicrosoftGraphMailService(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration)
{
    private const string SubjectPrefix = "[HRM]";

    public Task SendAsync(
        string senderEmail,
        string recipientEmail,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken) =>
        SendAsync(senderEmail, [recipientEmail], subject, htmlBody, cancellationToken);

    public Task SendAsync(
        string senderEmail,
        IReadOnlyCollection<string> recipientEmails,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken) =>
        SendCoreAsync(senderEmail, null, recipientEmails, subject, htmlBody, cancellationToken);

    internal Task SendFromAsync(
        string mailboxEmail,
        string senderEmail,
        string recipientEmail,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken) =>
        string.Equals(mailboxEmail, senderEmail, StringComparison.OrdinalIgnoreCase)
            ? SendAsync(senderEmail, recipientEmail, subject, htmlBody, cancellationToken)
            : SendCoreAsync(mailboxEmail, senderEmail, [recipientEmail], subject, htmlBody, cancellationToken);

    private async Task SendCoreAsync(
        string mailboxEmail,
        string? fromEmail,
        IReadOnlyCollection<string> recipientEmails,
        string subject,
        string htmlBody,
        CancellationToken cancellationToken)
    {
        var recipients = recipientEmails
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Select(email => email.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (recipients.Length == 0)
            throw new InvalidOperationException("ไม่พบอีเมลผู้รับ");

        var tenantId = Required("AzureAd:TenantId");
        var clientId = Required("AzureAd:ClientId");
        var clientSecret = Required("AzureAd:ClientSecret");
        var client = httpClientFactory.CreateClient();

        using var tokenResponse = await client.PostAsync(
            $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenantId)}/oauth2/v2.0/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["scope"] = "https://graph.microsoft.com/.default",
                ["grant_type"] = "client_credentials"
            }), cancellationToken);

        var tokenJson = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
        if (!tokenResponse.IsSuccessStatusCode)
            throw new InvalidOperationException($"ขอสิทธิ์ส่งอีเมลจาก Microsoft Graph ไม่สำเร็จ ({(int)tokenResponse.StatusCode})");

        var accessToken = JsonDocument.Parse(tokenJson).RootElement
            .GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Microsoft Graph ไม่ได้ส่ง access token กลับมา");

        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(mailboxEmail)}/sendMail");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var prefixedSubject = subject.StartsWith(SubjectPrefix, StringComparison.OrdinalIgnoreCase)
            ? subject
            : $"{SubjectPrefix} {subject}";
        request.Content = fromEmail is null
            ? JsonContent.Create(new
            {
                message = new
                {
                    subject = prefixedSubject,
                    body = new { contentType = "HTML", content = htmlBody },
                    toRecipients = recipients.Select(address =>
                        new { emailAddress = new { address } }).ToArray()
                },
                saveToSentItems = true
            })
            : CreateMimeContent(fromEmail, recipients, prefixedSubject, htmlBody);

        using var sendResponse = await client.SendAsync(request, cancellationToken);
        if (!sendResponse.IsSuccessStatusCode)
        {
            var responseText = await sendResponse.Content.ReadAsStringAsync(cancellationToken);
            var safeDetail = responseText.Length > 500 ? responseText[..500] : responseText;
            throw new InvalidOperationException(
                $"Microsoft Graph ส่งอีเมลไม่สำเร็จ ({(int)sendResponse.StatusCode}): {safeDetail}");
        }
    }

    private static StringContent CreateMimeContent(
        string fromEmail, string[] recipients, string subject, string htmlBody)
    {
        var from = new MailAddress(fromEmail).Address;
        var to = string.Join(",\r\n ", recipients.Select(address => $"<{new MailAddress(address).Address}>"));
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(htmlBody), Base64FormattingOptions.InsertLineBreaks);
        var mime = string.Join("\r\n", $"From: <{from}>", $"To: {to}", $"Subject: {EncodeMimeSubject(subject)}",
            "MIME-Version: 1.0", "Content-Type: text/html; charset=UTF-8", "Content-Transfer-Encoding: base64", "", body, "");
        return new StringContent(Convert.ToBase64String(Encoding.UTF8.GetBytes(mime)), Encoding.ASCII, "text/plain");
    }

    private static string EncodeMimeSubject(string subject)
    {
        // Keep each RFC 2047 encoded word below 75 characters without splitting Unicode characters.
        const int maxBytesPerWord = 42;
        var words = new List<string>();
        var word = new StringBuilder();
        var byteCount = 0;
        foreach (var rune in subject.EnumerateRunes())
        {
            if (byteCount + rune.Utf8SequenceLength > maxBytesPerWord)
            {
                words.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(word.ToString()))}?=");
                word.Clear();
                byteCount = 0;
            }
            word.Append(rune.ToString());
            byteCount += rune.Utf8SequenceLength;
        }
        words.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(word.ToString()))}?=");
        return string.Join("\r\n ", words);
    }

    public static string BuildBody(
        string senderName,
        string recipientName,
        string leaveTypeName,
        DateOnly leaveDate,
        string note)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var dateText = leaveDate.ToString("dd/MM/yyyy");

        return $$"""
            <div style="font-family:Arial,'Tahoma',sans-serif;color:#1e293b;line-height:1.6">
              <h2 style="color:#172442">แจ้งข้อมูลจากหัวหน้างาน</h2>
              <p>เรียน {{E(recipientName)}}</p>
              <table style="border-collapse:collapse;width:100%;max-width:680px">
                <tr><td style="padding:8px;border:1px solid #e2e8f0;font-weight:bold">ประเภทการลา</td><td style="padding:8px;border:1px solid #e2e8f0">{{E(leaveTypeName)}}</td></tr>
                <tr><td style="padding:8px;border:1px solid #e2e8f0;font-weight:bold">วันที่</td><td style="padding:8px;border:1px solid #e2e8f0">{{E(dateText)}}</td></tr>
                <tr><td style="padding:8px;border:1px solid #e2e8f0;font-weight:bold">หมายเหตุ</td><td style="padding:8px;border:1px solid #e2e8f0;white-space:pre-wrap">{{E(string.IsNullOrWhiteSpace(note) ? "-" : note)}}</td></tr>
              </table>
              <p>ผู้แจ้ง: {{E(senderName)}}</p>
              <p style="color:#64748b;font-size:12px">อีเมลนี้เป็นการแจ้งข้อมูลเท่านั้น ไม่ใช่เอกสารลาและไม่มีผลต่อโควตาวันลา</p>
            </div>
            """;
    }

    private string Required(string key) => configuration[key]
        ?? throw new InvalidOperationException($"ยังไม่ได้ตั้งค่า {key}");
}
