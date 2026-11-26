using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using HrProject.Shared.Models;

namespace HrProject.Api.Services;

// Reads values only. Formulas, external links, macros and workbook code are never evaluated.
public static class DataImportWorkbook
{
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    public sealed record Sheet(string Name, List<ImportSourceRow> Rows);

    public static List<Sheet> Read(string fileName, string content)
    {
        if (!fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("รองรับเฉพาะไฟล์ .xlsx");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(content); }
        catch (FormatException) { throw new InvalidDataException("ไฟล์ไม่ถูกต้อง"); }
        if (bytes.Length > 10 * 1024 * 1024) throw new InvalidDataException("ไฟล์ต้องไม่เกิน 10 MB");
        using var stream = new MemoryStream(bytes);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        if (zip.Entries.Count > 2000 || zip.Entries.Sum(e => e.Length) > 80 * 1024 * 1024)
            throw new InvalidDataException("ไฟล์มีข้อมูลมากเกินขนาดที่รองรับ");
        XDocument Load(string path)
        {
            var entry = zip.GetEntry(path) ?? throw new InvalidDataException($"ไม่พบส่วนประกอบ {path}");
            using var input = entry.Open();
            using var reader = XmlReader.Create(input, new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 80 * 1024 * 1024 });
            return XDocument.Load(reader);
        }
        var strings = zip.GetEntry("xl/sharedStrings.xml") is null ? [] : Load("xl/sharedStrings.xml")
            .Descendants(Ns + "si").Select(si => string.Concat(si.Descendants(Ns + "t").Select(t => t.Value))).ToArray();
        var dateStyles = new Dictionary<int, bool>();
        if (zip.GetEntry("xl/styles.xml") is not null)
        {
            var styles = Load("xl/styles.xml");
            var formats = styles.Descendants(Ns + "numFmt").ToDictionary(
                x => (int)x.Attribute("numFmtId")!, x => (string?)x.Attribute("formatCode") ?? "");
            var xfs = styles.Root?.Element(Ns + "cellXfs")?.Elements(Ns + "xf").ToList() ?? [];
            for (var i = 0; i < xfs.Count; i++)
            {
                var id = (int?)xfs[i].Attribute("numFmtId") ?? 0;
                // True = date/datetime; False = time-only.
                if (id is >= 14 and <= 17 or 22) dateStyles[i] = true;
                else if (id is >= 18 and <= 21 or >= 45 and <= 47) dateStyles[i] = false;
                else if (formats.TryGetValue(id, out var format))
                {
                    var f = System.Text.RegularExpressions.Regex.Replace(format.ToLowerInvariant(), "\"[^\"]*\"|\\\\.", "");
                    if (f.Contains('y') || f.Contains('d')) dateStyles[i] = true;
                    else if (f.Contains('h') || f.Contains('s')) dateStyles[i] = false;
                }
            }
        }
        var workbook = Load("xl/workbook.xml");
        if ((bool?)workbook.Root?.Element(Ns + "workbookPr")?.Attribute("date1904") == true)
            throw new InvalidDataException("ไฟล์ใช้ระบบวันที่ 1904 กรุณาบันทึกเป็นระบบวันที่ 1900 ก่อนนำเข้า");
        var relationships = Load("xl/_rels/workbook.xml.rels").Root!.Elements()
            .Where(x => (string?)x.Attribute("TargetMode") != "External")
            .ToDictionary(x => (string)x.Attribute("Id")!, x => (string)x.Attribute("Target")!);
        XNamespace rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        var result = new List<Sheet>();
        foreach (var tab in workbook.Descendants(Ns + "sheet"))
        {
            if (result.Count >= 30) throw new InvalidDataException("รองรับไม่เกิน 30 ชีต");
            if (!relationships.TryGetValue((string?)tab.Attribute(rel + "id") ?? "", out var target)) continue;
            var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            if (path.Contains("..", StringComparison.Ordinal)) throw new InvalidDataException("เส้นทางชีตไม่ถูกต้อง");
            var rows = new List<ImportSourceRow>();
            foreach (var row in Load(path).Descendants(Ns + "sheetData").Elements(Ns + "row"))
            {
                var cells = new Dictionary<string, string>();
                foreach (var cell in row.Elements(Ns + "c"))
                {
                    var address = (string?)cell.Attribute("r") ?? "";
                    var column = new string(address.TakeWhile(char.IsLetter).ToArray());
                    if (column.Length == 0) continue;
                    if (cells.Count >= 250) throw new InvalidDataException("รองรับไม่เกิน 250 คอลัมน์ต่อแถว");
                    var type = (string?)cell.Attribute("t");
                    var value = cell.Element(Ns + "v")?.Value ?? "";
                    if (cell.Element(Ns + "f") is not null)
                        value = "#FORMULA!"; // Require a values-only export, never trust stale formula caches.
                    else if (type == "s") value = strings[int.Parse(value, CultureInfo.InvariantCulture)];
                    else if (type == "inlineStr") value = string.Concat(cell.Descendants(Ns + "t").Select(t => t.Value));
                    else if (dateStyles.TryGetValue((int?)cell.Attribute("s") ?? 0, out var isDate) &&
                             double.TryParse(value, CultureInfo.InvariantCulture, out var number))
                    {
                        var date = DateTime.FromOADate(number);
                        value = date.ToString(isDate ? "yyyy-MM-dd HH:mm:ss" : "HH:mm:ss", CultureInfo.InvariantCulture);
                    }
                    if (value.Length > 8000) throw new InvalidDataException($"เซลล์ {address} ยาวเกิน 8,000 ตัวอักษร");
                    cells[column] = value.Trim();
                }
                if (cells.Values.All(string.IsNullOrWhiteSpace)) continue;
                rows.Add(new ImportSourceRow((int?)row.Attribute("r") ?? rows.Count + 1, cells));
                if (rows.Count > 10020) throw new InvalidDataException("รองรับไม่เกิน 10,000 รายการต่อชีต");
            }
            result.Add(new Sheet((string?)tab.Attribute("name") ?? "Sheet", rows));
        }
        if (result.Count == 0) throw new InvalidDataException("ไม่พบชีตข้อมูล");
        return result;
    }

    public static byte[] Template(IEnumerable<string> headers)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Entry(string name, string xml) { using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); writer.Write(xml); }
            Entry("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/></Types>");
            Entry("_rels/.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>");
            Entry("xl/workbook.xml", $"<workbook xmlns=\"{Ns}\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Import\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>");
            Entry("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/></Relationships>");
            var row = new XElement(Ns + "row", new XAttribute("r", 1), headers.Select((h, i) =>
                new XElement(Ns + "c", new XAttribute("r", ColumnName(i) + "1"), new XAttribute("t", "inlineStr"), new XElement(Ns + "is", new XElement(Ns + "t", h)))));
            Entry("xl/worksheets/sheet1.xml", new XElement(Ns + "worksheet", new XElement(Ns + "sheetData", row)).ToString());
        }
        return output.ToArray();
    }

    private static string ColumnName(int index) => index < 26 ? ((char)('A' + index)).ToString() : ((char)('A' + index / 26 - 1)).ToString() + (char)('A' + index % 26);
}
