using System.IO.Compression;
using System.Text;
using System.Xml;
using HrProject.Shared;
using HrProject.Shared.Models;

namespace HrProject.Api.Tools;

internal static class QBonusWorkbookWriter
{
    public static byte[] Write(IReadOnlyList<QBonusResultDto> rows, int year, int quarter)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            AddText(archive, "[Content_Types].xml", """
                <?xml version="1.0" encoding="utf-8"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />
                  <Default Extension="xml" ContentType="application/xml" />
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml" />
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml" />
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml" />
                </Types>
                """);
            AddText(archive, "_rels/.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml" />
                </Relationships>
                """);
            AddText(archive, "xl/workbook.xml", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="Absent Q{quarter}_{year}" sheetId="1" r:id="rId1" /></sheets>
                </workbook>
                """);
            AddText(archive, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="utf-8"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml" />
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml" />
                </Relationships>
                """);
            AddText(archive, "xl/styles.xml", $"""
                <?xml version="1.0" encoding="utf-8"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <numFmts count="1"><numFmt numFmtId="164" formatCode="0.###%"/></numFmts>
                  <fonts count="2">
                    <font><sz val="{XlsxExportStyle.FontSize}"/><name val="{XlsxExportStyle.FontName}"/></font>
                    <font><b/><sz val="{XlsxExportStyle.FontSize}"/><name val="{XlsxExportStyle.FontName}"/></font>
                  </fonts>
                  <fills count="2">
                    <fill><patternFill patternType="none"/></fill>
                    <fill><patternFill patternType="gray125"/></fill>
                  </fills>
                  <borders count="1">
                    <border><left/><right/><top/><bottom/><diagonal/></border>
                  </borders>
                  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                  <cellXfs count="3">
                    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment wrapText="0"/></xf>
                    <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1" applyAlignment="1"><alignment horizontal="center" vertical="center" wrapText="0"/></xf>
                    <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1"><alignment wrapText="0"/></xf>
                  </cellXfs>
                  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                </styleSheet>
                """);
            WriteSheet(archive, "xl/worksheets/sheet1.xml",
                ["Code", "Name", "Department", "มาสาย(ครั้ง)", "มาสาย(นาที)",
                 "ป่วยใบแพทย์(ชม.)", "ป่วยไม่แพทย์(ชม.)", "พักร้อน(ชม.)", "ขาดงาน(นาที)",
                 "ลาหักเงิน(ชม.)", "ลาคลอด/ลาบวช(ชม.)", "หัวหน้า", "หมายเหตุ",
                 "มาสายครั้ง %", "มาสายนาที %", "สาย", "ป่วยใบแพทย์", "ป่วยไม่แพทย์",
                 "ขาดงาน", "ลากิจ(ไม่รับเงินเดือน)", "ลาคลอด/ลาบวช", "รวมหัก (%)",
                 "Waive", "%", "รวมหัก (%)"],
                rows.Select(row => new object?[]
                {
                    row.EmployeeId, row.EmployeeName, row.Department,
                    row.LateOccurrences, row.LateMinutes,
                    SumQuantity(row, "SICK_CERT"), SumQuantity(row, "SICK_NO_CERT"),
                    SumQuantity(row, "VACATION"), row.AbsentMinutes,
                    SumQuantity(row, "PERSONAL"),
                    SumQuantity(row, "UNPAID", "PATERNITY", "ORDINATION"),
                    // The original has these columns, but the current system has no matching source.
                    null, null,
                    ExcelPercent(row.LateOccurrencePercent), ExcelPercent(row.LateMinutesPercent),
                    ExcelPercent(row.LatePercent), ExcelPercent(SumGross(row, "SICK_CERT")),
                    ExcelPercent(SumGross(row, "SICK_NO_CERT")),
                    ExcelPercent(SumGross(row, "ABSENT")), ExcelPercent(SumGross(row, "PERSONAL")),
                    ExcelPercent(SumGross(row, "UNPAID", "PATERNITY", "ORDINATION")),
                    ExcelPercent(row.GrossPercent), row.WaivedPercent > 0 ? "Waive" : "-",
                    ExcelPercent(row.WaivedPercent), ExcelPercent(row.NetPercent)
                }), [14, 15, 16, 17, 18, 19, 20, 21, 22, 24, 25]);
        }
        return stream.ToArray();
    }

    private static decimal SumQuantity(QBonusResultDto row, params string[] categories) =>
        row.Items.Where(item => categories.Contains(item.Category)).Sum(item => item.Quantity);

    private static decimal SumGross(QBonusResultDto row, params string[] categories) =>
        row.Items.Where(item => categories.Contains(item.Category)).Sum(item => item.GrossPercent);

    private static decimal ExcelPercent(decimal percent) => percent / 100m;

    private static void AddText(ZipArchive archive, string path, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void WriteSheet(ZipArchive archive, string path,
        string[] headers, IEnumerable<object?[]> records, int[] percentColumns)
    {
        using var stream = archive.CreateEntry(path).Open();
        using var xml = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false), CloseOutput = false
        });
        const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        xml.WriteStartDocument();
        xml.WriteStartElement("worksheet", ns);
        xml.WriteStartElement("sheetViews", ns);
        xml.WriteStartElement("sheetView", ns);
        xml.WriteAttributeString("workbookViewId", "0");
        xml.WriteAttributeString("showGridLines", "1");
        xml.WriteStartElement("pane", ns);
        xml.WriteAttributeString("ySplit", "1");
        xml.WriteAttributeString("topLeftCell", "A2");
        xml.WriteAttributeString("state", "frozen");
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteStartElement("sheetFormatPr", ns);
        xml.WriteAttributeString("defaultRowHeight", XlsxExportStyle.RowHeight);
        xml.WriteEndElement();
        xml.WriteStartElement("cols", ns);
        for (var column = 1; column <= headers.Length; column++)
        {
            xml.WriteStartElement("col", ns);
            xml.WriteAttributeString("min", column.ToString());
            xml.WriteAttributeString("max", column.ToString());
            xml.WriteAttributeString("width", Math.Max(column is 2 or 3 ? 28 : 18, headers[column - 1].Length + 4).ToString());
            xml.WriteAttributeString("customWidth", "1");
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
        xml.WriteStartElement("sheetData", ns);
        WriteRow(xml, ns, headers.Cast<object?>().ToArray(), 1, percentColumns);
        var index = 2;
        foreach (var record in records) WriteRow(xml, ns, record, index++, percentColumns);
        xml.WriteEndElement();
        xml.WriteStartElement("autoFilter", ns);
        xml.WriteAttributeString("ref", $"A1:{ColumnName(headers.Length)}{Math.Max(1, index - 1)}");
        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteEndDocument();
    }

    private static void WriteRow(XmlWriter xml, string ns, object?[] values, int rowNumber,
        int[] percentColumns)
    {
        xml.WriteStartElement("row", ns);
        xml.WriteAttributeString("r", rowNumber.ToString());
        xml.WriteAttributeString("ht", XlsxExportStyle.RowHeight);
        xml.WriteAttributeString("customHeight", "1");
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i];
            if (value is null) continue;
            xml.WriteStartElement("c", ns);
            xml.WriteAttributeString("r", $"{ColumnName(i + 1)}{rowNumber}");
            xml.WriteAttributeString("s", rowNumber == 1 ? "1" :
                percentColumns.Contains(i + 1) && value is not string ? "2" : "0");
            if (value is string text)
            {
                xml.WriteAttributeString("t", "inlineStr");
                xml.WriteStartElement("is", ns);
                xml.WriteElementString("t", ns, text.Length > 32767 ? text[..32767] : text);
                xml.WriteEndElement();
            }
            else
                xml.WriteElementString("v", ns, Convert.ToString(value,
                    System.Globalization.CultureInfo.InvariantCulture));
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }

    private static string ColumnName(int index)
    {
        var result = string.Empty;
        while (index > 0)
        {
            index--;
            result = (char)('A' + index % 26) + result;
            index /= 26;
        }
        return result;
    }
}
