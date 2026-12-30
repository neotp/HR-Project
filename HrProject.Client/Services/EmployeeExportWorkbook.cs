using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using HrProject.Shared;

namespace HrProject.Client.Services;

internal static class EmployeeExportWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string SheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly Regex EscapedText = new(@"_x[0-9a-fA-F]{4}_|[\x00-\x08\x0B\x0C\x0E-\x1F\uFFFE\uFFFF]",
        RegexOptions.CultureInvariant);

    public static byte[] Write(string[] headers, IReadOnlyList<string[]> rows,
        string sheetName = "ข้อมูลพนักงาน", int[]? numericColumns = null)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddText(archive, "[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);
            AddText(archive, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            AddText(archive, "xl/workbook.xml", $"""
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                  <sheets><sheet name="{System.Security.SecurityElement.Escape(sheetName)}" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            AddText(archive, "xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            AddText(archive, "xl/styles.xml", $"""
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                  <fonts count="2"><font><sz val="{XlsxExportStyle.FontSize}"/><name val="{XlsxExportStyle.FontName}"/></font><font><b/><sz val="{XlsxExportStyle.FontSize}"/><name val="{XlsxExportStyle.FontName}"/></font></fonts>
                  <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
                  <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
                  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                  <cellXfs count="3">
                    <xf numFmtId="49" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1"><alignment wrapText="0"/></xf>
                    <xf numFmtId="49" fontId="1" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyFont="1" applyAlignment="1"><alignment wrapText="0"/></xf>
                    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1"><alignment wrapText="0"/></xf>
                  </cellXfs>
                  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
                </styleSheet>
                """);
            WriteSheet(archive, headers, rows, numericColumns);
        }
        return output.ToArray();
    }

    private static void AddText(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static void WriteSheet(ZipArchive archive, string[] headers, IReadOnlyList<string[]> rows, int[]? numericColumns)
    {
        using var stream = archive.CreateEntry("xl/worksheets/sheet1.xml").Open();
        using var xml = XmlWriter.Create(stream, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            NewLineHandling = NewLineHandling.Entitize
        });
        xml.WriteStartDocument();
        xml.WriteStartElement("worksheet", SheetNamespace);
        xml.WriteStartElement("sheetFormatPr", SheetNamespace);
        xml.WriteAttributeString("defaultRowHeight", XlsxExportStyle.RowHeight);
        xml.WriteEndElement();
        xml.WriteStartElement("cols", SheetNamespace);
        for (var column = 0; column < headers.Length; column++)
        {
            var width = Math.Clamp(headers[column].Length + 4, 12, 68);
            foreach (var row in rows)
            {
                if (width == 68) break;
                width = Math.Max(width, Math.Min((row[column]?.Length ?? 0) + 3, 68));
            }
            var columnNumber = (column + 1).ToString(CultureInfo.InvariantCulture);
            xml.WriteStartElement("col", SheetNamespace);
            xml.WriteAttributeString("min", columnNumber);
            xml.WriteAttributeString("max", columnNumber);
            xml.WriteAttributeString("width", width.ToString(CultureInfo.InvariantCulture));
            xml.WriteAttributeString("customWidth", "1");
            xml.WriteEndElement();
        }
        xml.WriteEndElement();

        var columnNames = Enumerable.Range(1, headers.Length).Select(ColumnName).ToArray();
        xml.WriteStartElement("sheetData", SheetNamespace);
        WriteRow(headers, 1);
        for (var row = 0; row < rows.Count; row++)
            WriteRow(rows[row], row + 2);
        xml.WriteEndElement();
        xml.WriteEndElement();

        void WriteRow(string[] values, int index)
        {
            var rowNumber = index.ToString(CultureInfo.InvariantCulture);
            xml.WriteStartElement("row", SheetNamespace);
            xml.WriteAttributeString("r", rowNumber);
            xml.WriteAttributeString("ht", XlsxExportStyle.RowHeight);
            xml.WriteAttributeString("customHeight", "1");
            for (var column = 0; column < values.Length; column++)
            {
                var value = values[column];
                if (string.IsNullOrEmpty(value)) continue;
                xml.WriteStartElement("c", SheetNamespace);
                xml.WriteAttributeString("r", columnNames[column] + rowNumber);
                if (index > 1 && numericColumns?.Contains(column) == true &&
                    decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                {
                    xml.WriteAttributeString("s", "2");
                    xml.WriteElementString("v", SheetNamespace, number.ToString(CultureInfo.InvariantCulture));
                    xml.WriteEndElement();
                    continue;
                }
                xml.WriteAttributeString("t", "inlineStr");
                if (index == 1) xml.WriteAttributeString("s", "1");
                xml.WriteStartElement("is", SheetNamespace);
                xml.WriteStartElement("t", SheetNamespace);
                xml.WriteAttributeString("xml", "space", null, "preserve");
                xml.WriteString(EscapedText.Replace(value, match => match.Length == 1
                    ? $"_x{(int)match.Value[0]:X4}_"
                    : "_x005F_" + match.Value[1..]));
                xml.WriteEndElement();
                xml.WriteEndElement();
                xml.WriteEndElement();
            }
            xml.WriteEndElement();
        }
    }

    private static string ColumnName(int index)
    {
        var name = string.Empty;
        for (; index > 0; index /= 26)
        {
            index--;
            name = (char)('A' + index % 26) + name;
        }
        return name;
    }
}
