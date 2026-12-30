using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.VisualBasic.FileIO;

namespace HrProject.Client.Services;

internal static class QuotaAttachmentTextPreview
{
    public const int MaxRows = 60;
    public const int MaxColumns = 20;
    public const int MaxSheets = 5;
    private const int MaxPartBytes = 4 * 1024 * 1024;
    private const int MaxTextLength = 60_000;
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace Drawing = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace OfficeRelationship = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRelationship = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static string? Read(string fileName, byte[] content)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        using var stream = new MemoryStream(content, writable: false);
        if (extension == ".txt")
        {
            using var reader = new StreamReader(stream);
            var buffer = new char[MaxTextLength + 1];
            return Limit(new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length)));
        }

        if (extension is not (".docx" or ".pptx" or ".zip"))
            return null;

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return Limit(extension switch
        {
            ".docx" => string.Join("\n", ReadParagraphs(ReadPart(archive.GetEntry("word/document.xml")), Word)),
            ".pptx" => string.Join("\n\n", NumberedParts(archive, "ppt/slides/slide").Take(12)
                .Select(part => $"สไลด์ {part.Number}\n{string.Join("\n", ReadParagraphs(ReadPart(part.Entry), Drawing))}")),
            _ => string.Join("\n", archive.Entries.Take(150).Select(entry => entry.FullName))
        });
    }

    public static IReadOnlyList<QuotaPreviewTable> ReadTables(string fileName, byte[] content)
    {
        using var stream = new MemoryStream(content, writable: false);
        if (Path.GetExtension(fileName).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            return [ReadCsv(stream)];

        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        return ReadSheets(archive).ToList();
    }

    private static QuotaPreviewTable ReadCsv(MemoryStream stream)
    {
        var separators = new[] { ',', ';', '\t' };
        var counts = new int[separators.Length];
        using (var sample = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true))
        {
            var quoted = false;
            for (var index = 0; index < 16_384; index++)
            {
                var next = sample.Read();
                if (next < 0) break;
                if (next == '"') quoted = !quoted;
                if (quoted) continue;
                if (next is '\n' or '\r') break;
                var separator = Array.IndexOf(separators, (char)next);
                if (separator >= 0) counts[separator]++;
            }
        }
        stream.Position = 0;
        using var parser = new TextFieldParser(stream)
        {
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = false
        };
        parser.SetDelimiters(separators[Array.IndexOf(counts, counts.Max())].ToString());
        var rows = new List<QuotaPreviewRow>();
        while (rows.Count < MaxRows && !parser.EndOfData)
        {
            var fields = parser.ReadFields();
            if (fields is not null)
                rows.Add(new QuotaPreviewRow(rows.Count + 1,
                    fields.Take(MaxColumns).Select(field => new QuotaPreviewCell(LimitCell(field))).ToArray()));
        }
        return new QuotaPreviewTable("CSV", rows);
    }

    private static IEnumerable<QuotaPreviewTable> ReadSheets(ZipArchive archive)
    {
        var strings = ReadPart(archive.GetEntry("xl/sharedStrings.xml"))?
            .Descendants(Sheet + "si").Select(element => ReadText(element, Sheet)).ToArray() ?? [];
        var workbook = ReadPart(archive.GetEntry("xl/workbook.xml"));
        var styles = new ExcelPreviewStyles(ReadPart(archive.GetEntry("xl/styles.xml")),
            ReadPart(archive.GetEntry("xl/theme/theme1.xml")), Sheet,
            (bool?)workbook?.Root?.Element(Sheet + "workbookPr")?.Attribute("date1904") == true);
        foreach (var part in GetWorksheetParts(archive, workbook).Take(MaxSheets))
        {
            var worksheet = ReadPart(part.Entry);
            if (worksheet is null) continue;
            var sheetRows = worksheet.Root?.Element(Sheet + "sheetData")?.Elements(Sheet + "row").Take(MaxRows)
                .Select((row, index) => (Number: (int?)row.Attribute("r") ?? index + 1, Row: row))
                .Where(item => item.Number is >= 1 and <= 1_048_576).ToArray() ?? [];
            if (sheetRows.Length == 0)
            {
                yield return new QuotaPreviewTable(part.Name, [], []);
                continue;
            }

            var first = sheetRows.Min(item => item.Number);
            var last = Math.Min(first + MaxRows - 1, sheetRows.Max(item => item.Number));
            var merges = worksheet.Descendants(Sheet + "mergeCell")
                .Select(merge => ((string?)merge.Attribute("ref") ?? "").Split(':'))
                .Where(bounds => bounds.Length == 2)
                .Select(bounds => (First: Address(bounds[0]), Last: Address(bounds[1])))
                .Where(merge => merge.First.Row >= first && merge.First.Row <= last &&
                    merge.First.Column is >= 1 and <= MaxColumns &&
                    merge.Last.Row >= merge.First.Row && merge.Last.Column >= merge.First.Column)
                .ToArray();
            if (merges.Length > 0)
                last = Math.Min(first + MaxRows - 1, Math.Max(last, merges.Max(merge => merge.Last.Row)));

            var rows = Enumerable.Range(first, last - first + 1)
                .Select(number => new QuotaPreviewRow(number, new QuotaPreviewCell?[MaxColumns])).ToArray();
            foreach (var item in sheetRows.Where(item => item.Number <= last))
            {
                var row = rows[item.Number - first];
                ReadRow(item.Row, row.Cells, strings, styles);
                rows[item.Number - first] = row with { Height = (double?)item.Row.Attribute("ht") };
            }
            ApplyTableHeaders(archive, part.Entry, worksheet, rows, first, last, styles);

            foreach (var merge in merges)
            {
                var endRow = Math.Min(merge.Last.Row, last);
                var endColumn = Math.Min(merge.Last.Column, MaxColumns);
                var cells = rows[merge.First.Row - first].Cells;
                var anchor = cells[merge.First.Column - 1] ?? new QuotaPreviewCell("");
                if (anchor.Covered) continue;
                cells[merge.First.Column - 1] = anchor with
                {
                    RowSpan = endRow - merge.First.Row + 1,
                    ColumnSpan = endColumn - merge.First.Column + 1
                };
                for (var row = merge.First.Row; row <= endRow; row++)
                    for (var column = merge.First.Column; column <= endColumn; column++)
                        if (row != merge.First.Row || column != merge.First.Column)
                            rows[row - first].Cells[column - 1] = new QuotaPreviewCell("", Covered: true);
            }

            var columnCount = rows.Max(row => Array.FindLastIndex(row.Cells, cell => cell is not null)) + 1;
            yield return new QuotaPreviewTable(part.Name, rows.Select(row => row with { Cells = row.Cells[..columnCount] }).ToArray(),
                ReadColumnWidths(worksheet, columnCount));
        }
    }

    private static void ApplyTableHeaders(ZipArchive archive, ZipArchiveEntry sheetEntry, XDocument worksheet,
        QuotaPreviewRow[] rows, int first, int last, ExcelPreviewStyles styles)
    {
        var tableParts = worksheet.Root?.Element(Sheet + "tableParts")?.Elements(Sheet + "tablePart")
            .Select(part => (string?)part.Attribute(OfficeRelationship + "id")).ToHashSet();
        if (tableParts is null || tableParts.Count == 0) return;
        var sheetPath = new Uri(new Uri("https://workbook.invalid/"), sheetEntry.FullName);
        var relations = new Uri(sheetPath, $"_rels/{sheetEntry.Name}.rels").AbsolutePath.TrimStart('/');
        var links = ReadPart(archive.GetEntry(relations))?.Root?.Elements(PackageRelationship + "Relationship");
        foreach (var link in links ?? [])
        {
            if (!tableParts.Contains((string?)link.Attribute("Id")) ||
                (string?)link.Attribute("Type") is not { } type || !type.EndsWith("/table", StringComparison.Ordinal) ||
                (string?)link.Attribute("Target") is not { } target ||
                !Uri.TryCreate(sheetPath, target, out var location) || location.Host != sheetPath.Host)
                continue;
            var table = ReadPart(archive.GetEntry(location.AbsolutePath.TrimStart('/')))?.Root;
            if (table is null || (int?)table.Attribute("headerRowCount") == 0) continue;
            var bounds = ((string?)table.Attribute("ref") ?? "").Split(':');
            if (bounds.Length != 2) continue;
            var start = Address(bounds[0]);
            var end = Address(bounds[1]);
            if (start.Row < first || start.Row > last || start.Column is < 1 or > MaxColumns) continue;
            var css = styles.ReadTableHeaderStyle((string?)table.Element(Sheet + "tableStyleInfo")?.Attribute("name"));
            if (css.Length == 0) continue;
            for (var column = start.Column; column <= Math.Min(end.Column, MaxColumns); column++)
            {
                var cells = rows[start.Row - first].Cells;
                var cell = cells[column - 1] ?? new QuotaPreviewCell("");
                cells[column - 1] = cell with { Style = css + cell.Style };
            }
        }
    }

    private static IEnumerable<(ZipArchiveEntry Entry, string Name)> GetWorksheetParts(ZipArchive archive, XDocument? workbook)
    {
        var relationships = ReadPart(archive.GetEntry("xl/_rels/workbook.xml.rels"));
        if (workbook is null || relationships is null)
            return NumberedParts(archive, "xl/worksheets/sheet")
                .Select(part => (part.Entry, $"ชีต {part.Number}"));

        var targets = relationships.Descendants(PackageRelationship + "Relationship")
            .Where(link => ((string?)link.Attribute("Type"))?.EndsWith("/worksheet", StringComparison.Ordinal) == true)
            .ToDictionary(link => (string?)link.Attribute("Id") ?? "", link => (string?)link.Attribute("Target") ?? "");
        return workbook.Descendants(Sheet + "sheet")
            .Select((sheet, index) =>
            {
                var target = targets.GetValueOrDefault((string?)sheet.Attribute(OfficeRelationship + "id") ?? "", "");
                var path = target.StartsWith('/') ? target.TrimStart('/') : $"xl/{target}";
                return (Entry: archive.GetEntry(path), Name: (string?)sheet.Attribute("name") ?? $"ชีต {index + 1}");
            })
            .Where(part => part.Entry is not null)
            .Select(part => (part.Entry!, part.Name));
    }

    private static double[] ReadColumnWidths(XDocument worksheet, int count)
    {
        var defaultWidth = (double?)worksheet.Root?.Element(Sheet + "sheetFormatPr")?.Attribute("defaultColWidth") ?? 8.43;
        var widths = Enumerable.Repeat(defaultWidth, count).ToArray();
        foreach (var column in worksheet.Descendants(Sheet + "col"))
        {
            var min = Math.Max(1, (int?)column.Attribute("min") ?? 1);
            var max = Math.Min(count, (int?)column.Attribute("max") ?? min);
            var width = (double?)column.Attribute("width") ?? defaultWidth;
            for (var index = min; index <= max; index++)
                widths[index - 1] = width;
        }
        // Convert the workbook's character widths to em so the preview zoom scales the grid.
        return widths.Select(width => double.IsFinite(width) ? Math.Clamp((width * 7 + 5) / 14, 1, 100) : 4.6).ToArray();
    }

    private static void ReadRow(XElement row, QuotaPreviewCell?[] columns, string[] strings, ExcelPreviewStyles styles)
    {
        var lastColumn = 0;
        foreach (var cell in row.Elements(Sheet + "c"))
        {
            var column = Address((string?)cell.Attribute("r") ?? "").Column;
            if (column == 0) column = lastColumn + 1;
            if (column > columns.Length) continue;
            columns[column - 1] = styles.Cell(cell, strings);
            lastColumn = Math.Max(lastColumn, column);
        }
    }

    private static (int Column, int Row) Address(string reference)
    {
        var column = 0;
        var index = 0;
        while (index < reference.Length && reference[index] is >= 'A' and <= 'Z')
        {
            column = column * 26 + reference[index++] - 'A' + 1;
            if (column > 16_384) return (16_385, 0);
        }
        return (column, int.TryParse(reference.AsSpan(index), out var row) ? row : 0);
    }

    internal static string LimitCell(string text) => text.Length <= 1_000 ? text : text[..1_000] + "…";

    private static IEnumerable<(ZipArchiveEntry Entry, int Number)> NumberedParts(ZipArchive archive, string prefix) =>
        archive.Entries
            .Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal) &&
                            entry.FullName.EndsWith(".xml", StringComparison.Ordinal))
            .Select(entry => (Entry: entry, Number: int.TryParse(entry.FullName.AsSpan(prefix.Length,
                entry.FullName.Length - prefix.Length - 4), out var number) ? number : 0))
            .Where(part => part.Number > 0)
            .OrderBy(part => part.Number);

    private static IEnumerable<string> ReadParagraphs(XDocument? document, XNamespace ns) =>
        document?.Descendants(ns + "p").Take(250).Select(element => ReadText(element, ns)) ?? [];

    internal static string ReadText(XElement element, XNamespace ns)
    {
        var result = new StringBuilder();
        foreach (var text in element.Descendants(ns + "t"))
        {
            var value = text.Value;
            var remaining = 1_000 - result.Length;
            result.Append(value.AsSpan(0, Math.Min(value.Length, remaining)));
            if (result.Length == 1_000) break;
        }
        return result.ToString();
    }

    private static XDocument? ReadPart(ZipArchiveEntry? entry)
    {
        if (entry is null || entry.Length > MaxPartBytes)
            return null;
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxPartBytes
        });
        return XDocument.Load(reader);
    }

    private static string Limit(string text) =>
        text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "\n…";
}

internal sealed record QuotaPreviewTable(string Name, IReadOnlyList<QuotaPreviewRow> Rows, double[]? ColumnWidths = null)
{
    public int ColumnCount => Rows.Select(row => row.Cells.Length).DefaultIfEmpty().Max();
}

internal sealed record QuotaPreviewRow(int Number, QuotaPreviewCell?[] Cells, double? Height = null);
internal sealed record QuotaPreviewCell(string Text, string? Style = null, bool Wrap = false,
    int RowSpan = 1, int ColumnSpan = 1, bool Covered = false);
