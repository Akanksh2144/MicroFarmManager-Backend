using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>Opens an Excel file the way a spreadsheet does, and gives each sheet's rows. The server's other tests use it too.</summary>
internal static class ExcelReader
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relations = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Package = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>A cell is a string, a decimal or null. A date is the number Excel has for it.</summary>
    public static IReadOnlyDictionary<string, List<object?[]>> Read(byte[] file)
    {
        using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
        XDocument Open(string path)
        {
            using var part = zip.GetEntry(path)!.Open();
            return XDocument.Load(part);
        }

        // Every part has to be there and be proper XML, or Excel offers to repair the file.
        foreach (var entry in zip.Entries)
        {
            _ = Open(entry.FullName);
        }

        var paths = Open("xl/_rels/workbook.xml.rels").Descendants(Package + "Relationship").ToDictionary(r => r.Attribute("Id")!.Value, r => r.Attribute("Target")!.Value);
        return Open("xl/workbook.xml").Descendants(Main + "sheet").ToDictionary(
            sheet => sheet.Attribute("name")!.Value,
            sheet => Open($"xl/{paths[sheet.Attribute(Relations + "id")!.Value]}").Descendants(Main + "row").Select(Cells).ToList());
    }

    public static decimal ToExcel(this DateOnly day) => day.DayNumber - new DateOnly(1899, 12, 30).DayNumber;

    /// <summary>The cell of the row that starts with <paramref name="first"/>, under the heading <paramref name="heading"/> above it.</summary>
    public static decimal Amount(this List<object?[]> sheet, string first, string heading, int which = 0)
    {
        var row = sheet.Select((cells, at) => (cells, at)).Where(r => r.cells.Length > 0 && Equals(r.cells[0], first)).ElementAt(which);
        var column = sheet.Take(row.at).Last(r => r.Contains(heading)).ToList().IndexOf(heading);
        return (decimal)(row.cells[column] ?? 0m);
    }

    private static object?[] Cells(XElement row)
    {
        var cells = new List<object?>();
        foreach (var cell in row.Elements(Main + "c"))
        {
            var at = cell.Attribute("r")!.Value.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').Aggregate(0, (sum, letter) => sum * 26 + letter - 'A' + 1) - 1;
            while (cells.Count < at)
            {
                cells.Add(null);
            }

            cells.Add(cell.Element(Main + "is")?.Value as object
                ?? (cell.Element(Main + "v") is { } number ? decimal.Parse(number.Value, CultureInfo.InvariantCulture) : null));
        }

        return [.. cells];
    }
}
