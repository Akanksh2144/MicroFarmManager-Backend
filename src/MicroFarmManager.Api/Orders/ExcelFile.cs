using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace MicroFarmManager.Api.Orders;

/// <summary>How a cell looks. Each is a line of the styles in <see cref="ExcelFile"/>, in the same order.</summary>
internal enum ExcelLook
{
    Plain,
    Title,
    Heading,
    Note,
    Date,
    Money,
    Number,
    Rate,
    TotalText,
    TotalMoney,
    TotalNumber,

    /// <summary>A heading over numbers, which stand on the right. Sheets ask for <see cref="Heading"/>, and get this one there.</summary>
    NumberHeading,
}

/// <param name="Value">Text, a number, a <see cref="DateOnly"/>, or nothing.</param>
internal sealed record ExcelCell(object? Value, ExcelLook Look = ExcelLook.Plain)
{
    public static ExcelCell Money(decimal? amount, bool isTotal = false) => new(amount, isTotal ? ExcelLook.TotalMoney : ExcelLook.Money);

    public static ExcelCell Count(decimal? count, bool isTotal = false) => new(count, isTotal ? ExcelLook.TotalNumber : ExcelLook.Number);

    /// <summary>Even while it's empty, as the amounts of a cancelled bill are.</summary>
    public bool IsNumber => Look is ExcelLook.Money or ExcelLook.Number or ExcelLook.Rate or ExcelLook.TotalMoney or ExcelLook.TotalNumber;
}

/// <param name="Widths">How wide each column is, in letters.</param>
/// <param name="HeadingRow">The row that stays in place when people scroll, counted from 1. Null when nothing does.</param>
internal sealed record ExcelSheet(string Name, IReadOnlyList<double> Widths, IReadOnlyList<IReadOnlyList<ExcelCell>> Rows, int? HeadingRow = null);

/// <summary>
/// Writes an Excel file: a zip of a few small XML files. Text always stays text, so a name that starts with = is never a
/// formula, and amounts and dates are real ones that Excel can add up and sort.
/// </summary>
internal static class ExcelFile
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string Package = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const int LongestName = 31;

    /// <summary>Excel counts days from here.</summary>
    private static readonly DateOnly DayZero = new(1899, 12, 30);

    private static readonly string Styles = $"""
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <styleSheet xmlns="{Main}">
        <numFmts count="2"><numFmt numFmtId="164" formatCode="dd\-mmm\-yyyy"/><numFmt numFmtId="165" formatCode="#,##0.00"/></numFmts>
        <fonts count="4">
        <font><sz val="11"/><name val="Calibri"/></font>
        <font><b/><sz val="14"/><name val="Calibri"/></font>
        <font><b/><sz val="11"/><name val="Calibri"/></font>
        <font><sz val="11"/><color rgb="FF595959"/><name val="Calibri"/></font>
        </fonts>
        <fills count="3">
        <fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill>
        <fill><patternFill patternType="solid"><fgColor rgb="FFF0F0F0"/></patternFill></fill>
        </fills>
        <borders count="3">
        <border><left/><right/><top/><bottom/></border>
        <border><left/><right/><top/><bottom style="thin"><color rgb="FF8C8C8C"/></bottom></border>
        <border><left/><right/><top style="thin"><color rgb="FF8C8C8C"/></top><bottom/></border>
        </borders>
        <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
        <cellXfs count="12">
        <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
        <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>
        <xf numFmtId="0" fontId="2" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment vertical="center" wrapText="1"/></xf>
        <xf numFmtId="0" fontId="3" fillId="0" borderId="0" xfId="0" applyFont="1"/>
        <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1" applyAlignment="1"><alignment horizontal="left"/></xf>
        <xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
        <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
        <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
        <xf numFmtId="0" fontId="2" fillId="0" borderId="2" xfId="0" applyFont="1" applyBorder="1"/>
        <xf numFmtId="165" fontId="2" fillId="0" borderId="2" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/>
        <xf numFmtId="0" fontId="2" fillId="0" borderId="2" xfId="0" applyFont="1" applyBorder="1"/>
        <xf numFmtId="0" fontId="2" fillId="2" borderId="1" xfId="0" applyFont="1" applyFill="1" applyBorder="1" applyAlignment="1"><alignment horizontal="right" vertical="center" wrapText="1"/></xf>
        </cellXfs>
        <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
        </styleSheet>
        """;

    public static byte[] Write(IReadOnlyList<ExcelSheet> sheets)
    {
        using var file = new MemoryStream();
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            var all = Enumerable.Range(1, sheets.Count).ToList();
            Text(zip, "[Content_Types].xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                <Default Extension="xml" ContentType="application/xml"/>
                <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                {string.Concat(all.Select(n => $"""<Override PartName="/xl/worksheets/sheet{n}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>"""))}
                </Types>
                """);
            Text(zip, "_rels/.rels", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="{Package}"><Relationship Id="rId1" Type="{Relations}/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Text(zip, "xl/_rels/workbook.xml.rels", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="{Package}">
                {string.Concat(all.Select(n => $"""<Relationship Id="rId{n}" Type="{Relations}/worksheet" Target="worksheets/sheet{n}.xml"/>"""))}
                <Relationship Id="rId{sheets.Count + 1}" Type="{Relations}/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Text(zip, "xl/styles.xml", Styles);
            Xml(zip, "xl/workbook.xml", xml =>
            {
                xml.WriteStartElement("workbook", Main);
                xml.WriteAttributeString("xmlns", "r", null, Relations);
                xml.WriteStartElement("sheets", Main);
                foreach (var n in all)
                {
                    xml.WriteStartElement("sheet", Main);
                    xml.WriteAttributeString("name", sheets[n - 1].Name.Length <= LongestName ? sheets[n - 1].Name : sheets[n - 1].Name[..LongestName]);
                    xml.WriteAttributeString("sheetId", Whole(n));
                    xml.WriteAttributeString("r", "id", Relations, $"rId{n}");
                    xml.WriteEndElement();
                }

                xml.WriteEndElement();
                xml.WriteEndElement();
            });
            foreach (var n in all)
            {
                Xml(zip, $"xl/worksheets/sheet{n}.xml", xml => Sheet(xml, sheets[n - 1]));
            }
        }

        return file.ToArray();
    }

    private static void Sheet(XmlWriter xml, ExcelSheet sheet)
    {
        xml.WriteStartElement("worksheet", Main);
        // Every column fits on the page when it's printed, however many rows there are.
        xml.WriteStartElement("sheetPr", Main);
        Element(xml, "pageSetUpPr", ("fitToPage", "1"));
        xml.WriteEndElement();
        xml.WriteStartElement("sheetViews", Main);
        xml.WriteStartElement("sheetView", Main);
        xml.WriteAttributeString("workbookViewId", "0");
        if (sheet.HeadingRow is { } heading)
        {
            var below = $"A{Whole(heading + 1)}";
            Element(xml, "pane", ("ySplit", Whole(heading)), ("topLeftCell", below), ("activePane", "bottomLeft"), ("state", "frozen"));
            Element(xml, "selection", ("pane", "bottomLeft"), ("activeCell", below), ("sqref", below));
        }

        xml.WriteEndElement();
        xml.WriteEndElement();
        xml.WriteStartElement("cols", Main);
        for (var i = 0; i < sheet.Widths.Count; i++)
        {
            Element(xml, "col", ("min", Whole(i + 1)), ("max", Whole(i + 1)), ("width", sheet.Widths[i].ToString(CultureInfo.InvariantCulture)), ("customWidth", "1"));
        }

        xml.WriteEndElement();
        xml.WriteStartElement("sheetData", Main);
        for (var row = 0; row < sheet.Rows.Count; row++)
        {
            xml.WriteStartElement("row", Main);
            xml.WriteAttributeString("r", Whole(row + 1));
            for (var column = 0; column < sheet.Rows[row].Count; column++)
            {
                var cell = sheet.Rows[row][column];
                var isOverNumbers = cell.Look == ExcelLook.Heading && row + 1 < sheet.Rows.Count && sheet.Rows[row + 1].ElementAtOrDefault(column) is { IsNumber: true };
                Cell(xml, $"{Letters(column)}{Whole(row + 1)}", isOverNumbers ? cell with { Look = ExcelLook.NumberHeading } : cell);
            }

            xml.WriteEndElement();
        }

        xml.WriteEndElement();
        Element(xml, "pageMargins", ("left", "0.4"), ("right", "0.4"), ("top", "0.5"), ("bottom", "0.5"), ("header", "0.3"), ("footer", "0.3"));
        Element(xml, "pageSetup", ("paperSize", "9"), ("orientation", "landscape"), ("fitToWidth", "1"), ("fitToHeight", "0"));
        xml.WriteEndElement();
    }

    private static void Cell(XmlWriter xml, string at, ExcelCell cell)
    {
        xml.WriteStartElement("c", Main);
        xml.WriteAttributeString("r", at);
        xml.WriteAttributeString("s", Whole((int)cell.Look));
        switch (cell.Value)
        {
            case null or "":
                break;
            case string text:
                xml.WriteAttributeString("t", "inlineStr");
                xml.WriteStartElement("is", Main);
                xml.WriteStartElement("t", Main);
                xml.WriteAttributeString("xml", "space", null, "preserve");
                xml.WriteString(Printable(text));
                xml.WriteEndElement();
                xml.WriteEndElement();
                break;
            case DateOnly day:
                xml.WriteElementString("v", Main, Whole(day.DayNumber - DayZero.DayNumber));
                break;
            default:
                xml.WriteElementString("v", Main, Convert.ToDecimal(cell.Value, CultureInfo.InvariantCulture).ToString("0.############", CultureInfo.InvariantCulture));
                break;
        }

        xml.WriteEndElement();
    }

    /// <summary>A name someone typed can hold characters that no XML file may have.</summary>
    private static string Printable(string text)
    {
        var kept = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (XmlConvert.IsXmlChar(text[i]))
            {
                kept.Append(text[i]);
            }
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
            {
                kept.Append(text[i]).Append(text[++i]);
            }
        }

        return kept.ToString();
    }

    private static string Letters(int column) => column < 26 ? ((char)('A' + column)).ToString() : Letters(column / 26 - 1) + (char)('A' + column % 26);

    private static string Whole(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static void Element(XmlWriter xml, string name, params (string Name, string Value)[] attributes)
    {
        xml.WriteStartElement(name, Main);
        foreach (var (attribute, value) in attributes)
        {
            xml.WriteAttributeString(attribute, value);
        }

        xml.WriteEndElement();
    }

    private static void Text(ZipArchive zip, string path, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static void Xml(ZipArchive zip, string path, Action<XmlWriter> write)
    {
        using var xml = XmlWriter.Create(zip.CreateEntry(path, CompressionLevel.Optimal).Open(), new XmlWriterSettings { Encoding = new UTF8Encoding(false), CloseOutput = true });
        xml.WriteStartDocument(standalone: true);
        write(xml);
        xml.WriteEndDocument();
    }
}
