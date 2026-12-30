using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace HrProject.Api.Services;

internal static class LotusNotesDateFields
{
    private static readonly string[] DateFields = ["Birthday", "WorkDate", "PermDate", "Fund", "MarryDate"];
    private static readonly CultureInfo ThaiCulture = CultureInfo.GetCultureInfo("th-TH");
    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        // This JSON is carried as escaped XML text in STRDATA, not embedded in HTML.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string FormatPayload(string payload)
    {
        var fields = JsonNode.Parse(payload)?.AsObject();
        if (fields is null) return payload;

        // Older outbox entries can still contain invisible word separators from the draft.
        foreach (var field in fields.ToArray())
        {
            if (field.Value is JsonValue value && value.TryGetValue<string>(out var text) &&
                text.Contains('\u200B'))
                fields[field.Key] = text.Replace("\u200B", string.Empty, StringComparison.Ordinal);
        }

        // Normalize already-queued resignations when the outbox sends or retries them.
        if (fields["Quit"] is JsonValue quit && quit.TryGetValue<string>(out var status) && status == "2.Quit")
            fields["Quit"] = LotusNotesEmployeePayloadBuilder.QuitValue;

        foreach (var field in DateFields)
        {
            if (fields[field] is JsonValue value && value.TryGetValue<string>(out var text) &&
                TryFormatDate(text, out var formatted))
                fields[field] = formatted;
        }

        // This field also carries the local time the cancellation was confirmed.
        if (fields["CANCELSTARTAT"] is JsonValue timestamp && timestamp.TryGetValue<string>(out var dateTime))
        {
            var separator = dateTime.IndexOf(' ');
            if (separator > 0 && TryFormatDate(dateTime[..separator], out var formatted))
                fields["CANCELSTARTAT"] = formatted + dateTime[separator..];
        }

        return fields.ToJsonString(PayloadOptions);
    }

    private static bool TryFormatDate(string text, out string formatted)
    {
        formatted = string.Empty;
        var dateText = text.AsSpan().Trim();
        if (dateText.Length < 8) return false;

        var isYearFirst = dateText.Contains('-');
        var yearText = isYearFirst ? dateText[..4] : dateText[^4..];
        if (!int.TryParse(yearText, NumberStyles.None, CultureInfo.InvariantCulture, out var year))
            return false;

        // Older employee payloads could use the Thai calendar when formatted on a Thai host.
        var inputCulture = year is >= 2400 and < 2700 ? ThaiCulture : CultureInfo.InvariantCulture;
        if (!DateOnly.TryParseExact(dateText, isYearFirst ? "yyyy-MM-dd" : "d/M/yyyy",
                inputCulture, DateTimeStyles.None, out var date))
            return false;

        formatted = date.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
        return true;
    }
}
