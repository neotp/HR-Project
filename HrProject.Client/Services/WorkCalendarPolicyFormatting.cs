using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components;

namespace HrProject.Client.Services;

public static partial class WorkCalendarPolicyFormatting
{
    [GeneratedRegex(@"\[(/?)(b|i|u|large)\]")]
    private static partial Regex FormatMarker();

    public static MarkupString Render(string text)
    {
        var markers = FormatMarker().Matches(text);
        var openMarkers = new Dictionary<string, Stack<int>>(StringComparer.Ordinal);
        var pairedMarkers = new HashSet<int>();
        foreach (Match marker in markers)
        {
            var format = marker.Groups[2].Value;
            if (marker.Groups[1].Length == 0)
            {
                if (!openMarkers.TryGetValue(format, out var openings))
                    openMarkers.Add(format, openings = new Stack<int>());
                openings.Push(marker.Index);
            }
            else if (openMarkers.TryGetValue(format, out var matchingOpenings) && matchingOpenings.TryPop(out var opening))
            {
                pairedMarkers.Add(opening);
                pairedMarkers.Add(marker.Index);
            }
        }

        var html = new StringBuilder();
        var activeFormats = new Dictionary<string, int>(StringComparer.Ordinal);
        var position = 0;
        foreach (Match marker in markers)
        {
            if (!pairedMarkers.Contains(marker.Index))
                continue;

            AppendText(text[position..marker.Index]);
            var format = marker.Groups[2].Value;
            activeFormats[format] = activeFormats.GetValueOrDefault(format) + (marker.Groups[1].Length == 0 ? 1 : -1);
            position = marker.Index + marker.Length;
        }

        AppendText(text[position..]);
        return new MarkupString(html.ToString());

        void AppendText(string value)
        {
            if (value.Length == 0)
                return;

            var bold = activeFormats.GetValueOrDefault("b") > 0;
            var italic = activeFormats.GetValueOrDefault("i") > 0;
            var underline = activeFormats.GetValueOrDefault("u") > 0;
            var large = activeFormats.GetValueOrDefault("large") > 0;
            if (large) html.Append("<span style=\"font-size:1.25em\">");
            if (bold) html.Append("<strong>");
            if (italic) html.Append("<em>");
            if (underline) html.Append("<u>");
            html.Append(WebUtility.HtmlEncode(value));
            if (underline) html.Append("</u>");
            if (italic) html.Append("</em>");
            if (bold) html.Append("</strong>");
            if (large) html.Append("</span>");
        }
    }
}
