using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace HrProject.Client.Services;

internal sealed class ExcelPreviewStyles(XDocument? styles, XDocument? theme, XNamespace ns, bool date1904)
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly Regex FormatTokens = new(
        "\"[^\"]*\"|\\\\.|AM/PM|A/P|y+|m+|d+|h+|s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex FormatDirectives = new(
        @"\[(?![hms]+\])[^\]]*\]|_.|\*.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Currency = new(@"\[\$([^\-\]]*)(?:-[^\]]*)?\]");
    private static readonly string[] ThemeNames =
        ["lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
    private static readonly string[] IndexedColors =
    [
        "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF",
        "000000", "FFFFFF", "FF0000", "00FF00", "0000FF", "FFFF00", "FF00FF", "00FFFF",
        "800000", "008000", "000080", "808000", "800080", "008080", "C0C0C0", "808080",
        "9999FF", "993366", "FFFFCC", "CCFFFF", "660066", "FF8080", "0066CC", "CCCCFF",
        "000080", "FF00FF", "FFFF00", "00FFFF", "800080", "800000", "008080", "0000FF",
        "00CCFF", "CCFFFF", "CCFFCC", "FFFF99", "99CCFF", "FF99CC", "CC99FF", "FFCC99",
        "3366FF", "33CCCC", "99CC00", "FFCC00", "FF9900", "FF6600", "666699", "969696",
        "003366", "339966", "003300", "333300", "993300", "993366", "333399", "333333"
    ];
    private readonly XElement[] cellStyles = ReadList(styles, ns, "cellXfs");
    private readonly XElement[] fonts = ReadList(styles, ns, "fonts");
    private readonly XElement[] fills = ReadList(styles, ns, "fills");
    private readonly XElement[] borders = ReadList(styles, ns, "borders");
    private readonly XElement[] differentialStyles = ReadList(styles, ns, "dxfs");
    private readonly XElement[] tableStyles = ReadList(styles, ns, "tableStyles");
    private readonly XElement[] indexedColors = styles?.Root?.Element(ns + "colors")?
        .Element(ns + "indexedColors")?.Elements(ns + "rgbColor").ToArray() ?? [];
    private readonly string?[] themeColors = ReadThemeColors(theme);
    private readonly Dictionary<int, string> formats = styles?.Root?.Element(ns + "numFmts")?
        .Elements(ns + "numFmt")
        .Where(element => element.Attribute("numFmtId") is not null)
        .GroupBy(element => (int)element.Attribute("numFmtId")!)
        .ToDictionary(group => group.Key, group => (string?)group.First().Attribute("formatCode") ?? "") ?? [];

    public QuotaPreviewCell Cell(XElement cell, string[] strings)
    {
        var raw = cell.Element(ns + "v")?.Value ?? "";
        var type = (string?)cell.Attribute("t");
        var style = Get(cellStyles, (int?)cell.Attribute("s"));
        var numeric = (type is null or "n") && double.TryParse(raw, Invariant, out _);
        var text = type switch
        {
            "inlineStr" => QuotaAttachmentTextPreview.ReadText(cell, ns),
            "s" when int.TryParse(raw, out var index) && index >= 0 && index < strings.Length => strings[index],
            "b" => raw == "1" ? "TRUE" : "FALSE",
            _ when numeric => FormatNumber(raw, (int?)style?.Attribute("numFmtId") ?? 0),
            _ => raw
        };
        var alignment = style?.Element(ns + "alignment");
        var font = Get(fonts, (int?)style?.Attribute("fontId"));
        var fill = Get(fills, (int?)style?.Attribute("fillId"))?.Element(ns + "patternFill");
        var horizontal = (string?)alignment?.Attribute("horizontal") switch
        {
            "left" => "left",
            "center" or "centerContinuous" => "center",
            "right" => "right",
            _ => numeric ? "right" : type == "b" ? "center" : "left"
        };
        var vertical = (string?)alignment?.Attribute("vertical") switch
        {
            "top" => "top",
            "center" => "middle",
            _ => "bottom"
        };
        var family = (string?)font?.Element(ns + "name")?.Attribute("val");
        var size = (double?)font?.Element(ns + "sz")?.Attribute("val");
        var fontColor = Color(font?.Element(ns + "color"));
        var background = (string?)fill?.Attribute("patternType") == "solid" ? Color(fill?.Element(ns + "fgColor")) : null;
        var css = $"text-align:{horizontal};vertical-align:{vertical};";
        if (family is { Length: > 0 and <= 64 } && family.All(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '_'))
            css += $"font-family:'{family}',sans-serif;";
        if (size is >= 6 and <= 72)
            css += $"font-size:{(size.Value / 11).ToString("0.###", Invariant)}em;";
        if (font?.Element(ns + "b") is { } bold && (bool?)bold.Attribute("val") != false)
            css += "font-weight:700;";
        if (font?.Element(ns + "i") is { } italic && (bool?)italic.Attribute("val") != false)
            css += "font-style:italic;";
        if (fontColor is not null)
            css += $"color:{fontColor};";
        if (background is not null)
            css += $"background-color:{background};";
        css += BorderStyles(Get(borders, (int?)style?.Attribute("borderId")));

        return new QuotaPreviewCell(QuotaAttachmentTextPreview.LimitCell(text), css,
            Wrap: (bool?)alignment?.Attribute("wrapText") == true);
    }

    public string ReadTableHeaderStyle(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var header = tableStyles.FirstOrDefault(style => (string?)style.Attribute("name") == name)?
            .Elements(ns + "tableStyleElement").FirstOrDefault(element => (string?)element.Attribute("type") == "headerRow");
        if ((int?)header?.Attribute("dxfId") is not int styleIndex) return "";
        var style = Get(differentialStyles, styleIndex);
        var fill = style?.Element(ns + "fill")?.Element(ns + "patternFill");
        var font = style?.Element(ns + "font");
        var background = Color(fill?.Element(ns + "fgColor") ?? fill?.Element(ns + "bgColor"));
        var foreground = Color(font?.Element(ns + "color"));
        var css = background is not null ? $"background-color:{background};" : "";
        if (foreground is not null)
            css += $"color:{foreground};";
        if (font?.Element(ns + "b") is { } bold && (bool?)bold.Attribute("val") != false)
            css += "font-weight:700;";
        return css + BorderStyles(style?.Element(ns + "border"));
    }

    private string FormatNumber(string raw, int id)
    {
        var code = formats.GetValueOrDefault(id) ?? id switch
        {
            1 => "0", 2 => "0.00", 3 => "#,##0", 4 => "#,##0.00",
            9 => "0%", 10 => "0.00%", 11 => "0.00E+00",
            14 => "m/d/yy", 15 => "d-mmm-yy", 16 => "d-mmm", 17 => "mmm-yy",
            18 => "h:mm AM/PM", 19 => "h:mm:ss AM/PM", 20 => "h:mm", 21 => "h:mm:ss",
            22 => "m/d/yy h:mm", 37 => "#,##0;(#,##0)", 38 => "#,##0;(#,##0)",
            39 => "#,##0.00;(#,##0.00)", 40 => "#,##0.00;(#,##0.00)",
            45 => "mm:ss", 46 => "[h]:mm:ss", 47 => "mm:ss.0", 48 => "##0.0E+0",
            58 => "m/d/yyyy",
            _ => ""
        };
        if (code.Length is 0 or > 512 || !double.TryParse(raw, Invariant, out var value) || !double.IsFinite(value))
            return raw;
        if (code.StartsWith("[h]", StringComparison.OrdinalIgnoreCase) && value is >= 0 and < 2_958_466)
        {
            var time = TimeSpan.FromDays(value);
            return $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
        }
        code = Currency.Replace(code, token => $"\"{token.Groups[1].Value.Replace("\"", "")}\"");
        code = FormatDirectives.Replace(code, "");
        var primary = code.Split(';', 2)[0];
        var tokens = FormatTokens.Matches(primary);
        if (tokens.Any(token => char.IsLetter(token.Value[0])) &&
            !primary.Equals("General", StringComparison.OrdinalIgnoreCase))
        {
            if (value is < 0 or >= 2_958_466) return raw;
            // Excel's 1900 date system counts a fictitious leap day.
            var serial = date1904 ? value + 1462 : value < 60 ? value + 1 : value;
            if (serial >= 2_958_466) return raw;
            return DateTime.FromOADate(serial).ToString(ConvertDateFormat(primary, tokens), Invariant);
        }
        return code.IndexOfAny(['0', '#', '%']) >= 0 ? value.ToString(code, Invariant) : raw;
    }

    private static string ConvertDateFormat(string code, MatchCollection tokens)
    {
        var usesAmPm = code.Contains("AM/PM", StringComparison.OrdinalIgnoreCase) || code.Contains("A/P", StringComparison.OrdinalIgnoreCase);
        var previous = '\0';
        var format = FormatTokens.Replace(code, token =>
        {
            var text = token.Value.ToLowerInvariant();
            if (text is "am/pm" or "a/p") return "tt";
            if (!char.IsLetter(text[0])) return token.Value;
            var unit = text[0];
            var after = token.Index + token.Length;
            if (unit == 'm')
            {
                var next = tokens.FirstOrDefault(item => item.Index >= after);
                if (text.Length >= 3 || (previous != 'h' && next?.Value.StartsWith("s", StringComparison.OrdinalIgnoreCase) != true))
                    text = text.ToUpperInvariant();
            }
            else if (unit == 'h' && !usesAmPm)
            {
                text = text.ToUpperInvariant();
            }
            previous = unit;
            return text;
        });
        return format.Length == 1 ? "%" + format : format;
    }

    private string? Color(XElement? element)
    {
        if (element is null) return null;
        var raw = (string?)element.Attribute("rgb");
        if (raw is null && (int?)element.Attribute("theme") is int themeIndex && themeIndex >= 0 && themeIndex < themeColors.Length)
            raw = themeColors[themeIndex];
        if (raw is null && (int?)element.Attribute("indexed") is int index && index >= 0)
            raw = (string?)Get(indexedColors, index)?.Attribute("rgb") ??
                (index < IndexedColors.Length ? IndexedColors[index] : null);
        return FormatColor(raw, (double?)element.Attribute("tint") ?? 0);
    }

    private string BorderStyles(XElement? border)
    {
        if (border is null) return "";
        var css = new System.Text.StringBuilder();
        foreach (var side in new[] { "top", "right", "bottom", "left" })
        {
            var edge = border.Element(ns + side);
            var style = (string?)edge?.Attribute("style");
            var line = style switch
            {
                "hair" or "thin" => "1px solid",
                "medium" => "2px solid",
                "thick" => "3px solid",
                "double" => "3px double",
                "dotted" => "1px dotted",
                "dashed" or "dashDot" or "dashDotDot" => "1px dashed",
                "mediumDashed" or "mediumDashDot" or "mediumDashDotDot" or "slantDashDot" => "2px dashed",
                _ => null
            };
            if (line is not null)
                css.Append($"border-{side}:{line} {Color(edge?.Element(ns + "color")) ?? "#000000"};");
        }
        return css.ToString();
    }

    private static string?[] ReadThemeColors(XDocument? theme)
    {
        var colors = theme?.Descendants().FirstOrDefault(item => item.Name.LocalName == "clrScheme");
        return ThemeNames.Select(name =>
        {
            var entry = colors?.Elements().FirstOrDefault(item => item.Name.LocalName == name)?.Elements().FirstOrDefault();
            return (string?)entry?.Attribute("lastClr") ?? (string?)entry?.Attribute("val");
        }).ToArray();
    }

    private static string? FormatColor(string? raw, double tint)
    {
        if (raw is not { Length: 6 or 8 } || !raw.All(Uri.IsHexDigit)) return null;
        var rgb = raw[^6..];
        if (tint is 0 or < -1 or > 1 || !double.IsFinite(tint)) return "#" + rgb;

        var color = System.Drawing.Color.FromArgb(Convert.ToInt32(rgb[..2], 16),
            Convert.ToInt32(rgb[2..4], 16), Convert.ToInt32(rgb[4..], 16));
        var hue = color.GetHue() / 30;
        var lightness = color.GetBrightness();
        var tinted = tint < 0 ? lightness * (1 + tint) : lightness + (1 - lightness) * tint;
        var amplitude = color.GetSaturation() * Math.Min(tinted, 1 - tinted);
        int Channel(int offset)
        {
            var phase = (offset + hue) % 12;
            return (int)Math.Round(255 * (tinted - amplitude * Math.Max(-1, Math.Min(1, Math.Min(phase - 3, 9 - phase)))));
        }
        return $"#{Channel(0):X2}{Channel(8):X2}{Channel(4):X2}";
    }

    private static XElement[] ReadList(XDocument? document, XNamespace ns, string name) =>
        document?.Root?.Element(ns + name)?.Elements().ToArray() ?? [];

    private static XElement? Get(XElement[] elements, int? index) =>
        (index ?? 0) >= 0 && (index ?? 0) < elements.Length ? elements[index ?? 0] : null;
}
