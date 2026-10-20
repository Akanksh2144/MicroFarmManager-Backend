using System.Reflection;
using QRCoder;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Writer;

namespace MicroFarmManager.Api.Labels;

/// <summary>One printed label: a bold title, detail lines, and what the QR code encodes.</summary>
public sealed record LabelContent(string Title, IReadOnlyList<string> Lines, string? QrPayload);

public enum SheetSize
{
    Letter,
    A4,
}

/// <summary>
/// Draws labels into a PDF. One label per page sizes each page to the label
/// (roll-fed label printers); otherwise labels are tiled on Letter or A4 with
/// faint cut guides.
/// </summary>
public static class LabelPdf
{
    private const double PointsPerInch = 72;
    private const int QrQuietModules = 2;
    private const double MinTitleSize = 8;

    private static readonly byte[] RegularFontBytes = LoadFont("Inter-400");
    private static readonly byte[] BoldFontBytes = LoadFont("Inter-700");

    private readonly record struct Box(double X, double Y, double Width, double Height)
    {
        public double Bottom => Y + Height;
    }

    private readonly record struct Fonts(
        PdfDocumentBuilder.AddedFont Regular,
        PdfDocumentBuilder.AddedFont Bold);

    public static byte[] Render(IReadOnlyList<LabelContent> labels, LabelLayout layout, bool onePerPage, SheetSize sheet)
    {
        var (widthIn, heightIn) = LabelOptions.Sizes[layout.Size];
        var width = widthIn * PointsPerInch;
        var height = heightIn * PointsPerInch;

        using var document = new PdfDocumentBuilder();
        document.DocumentInformation.Title = "Labels";
        var fonts = new Fonts(
            document.AddTrueTypeFont(RegularFontBytes),
            document.AddTrueTypeFont(BoldFontBytes));

        if (onePerPage)
        {
            if (labels.Count == 0)
            {
                document.AddPage(width, height);
            }

            foreach (var label in labels)
            {
                var page = document.AddPage(width, height);
                Draw(page, height, fonts, label, layout, new Box(0, 0, width, height));
            }
        }
        else
        {
            var (pageWidth, pageHeight) = sheet == SheetSize.A4 ? (595.0, 842.0) : (612.0, 792.0);
            const double margin = 0.4 * PointsPerInch;
            const double gap = 0.1 * PointsPerInch;
            var columns = Math.Max(1, (int)((pageWidth - (2 * margin) + gap) / (width + gap)));
            var rows = Math.Max(1, (int)((pageHeight - (2 * margin) + gap) / (height + gap)));
            var perPage = columns * rows;
            var left = (pageWidth - (columns * width) - ((columns - 1) * gap)) / 2;

            if (labels.Count == 0)
            {
                document.AddPage(pageWidth, pageHeight);
            }

            for (var start = 0; start < labels.Count; start += perPage)
            {
                var page = document.AddPage(pageWidth, pageHeight);
                for (var i = 0; i < perPage && start + i < labels.Count; i++)
                {
                    var cell = new Box(
                        left + (i % columns * (width + gap)),
                        margin + (i / columns * (height + gap)),
                        width,
                        height);
                    page.SetStrokeColor(190, 190, 190);
                    page.DrawRectangle(
                        new PdfPoint(cell.X, pageHeight - cell.Bottom),
                        cell.Width,
                        cell.Height,
                        0.5,
                        fill: false);
                    Draw(page, pageHeight, fonts, labels[start + i], layout, cell);
                }
            }
        }

        return document.Build();
    }

    private static void Draw(
        PdfPageBuilder page,
        double pageHeight,
        Fonts fonts,
        LabelContent label,
        LabelLayout layout,
        Box box)
    {
        var pad = Math.Max(4, box.Height * 0.06);
        var inner = new Box(box.X + pad, box.Y + pad, box.Width - (2 * pad), box.Height - (2 * pad));
        var showQr = layout.Content != "text" && !string.IsNullOrEmpty(label.QrPayload);
        var showText = layout.Content != "qr" || !showQr;

        page.SetTextAndFillColor(0, 0, 0);
        page.SetStrokeColor(0, 0, 0);

        if (showQr && !showText)
        {
            var side = Math.Min(inner.Width, inner.Height);
            DrawQr(
                page,
                pageHeight,
                label.QrPayload!,
                new Box(inner.X + ((inner.Width - side) / 2), inner.Y + ((inner.Height - side) / 2), side, side));
            return;
        }

        var textArea = inner;
        if (showQr)
        {
            var side = Math.Min(inner.Height, inner.Width * 0.45);
            DrawQr(
                page,
                pageHeight,
                label.QrPayload!,
                new Box(inner.X, inner.Y + ((inner.Height - side) / 2), side, side));
            var gutter = pad * 0.75;
            textArea = new Box(inner.X + side + gutter, inner.Y, inner.Width - side - gutter, inner.Height);
        }

        DrawText(page, pageHeight, fonts, label, textArea);
    }

    /// <summary>
    /// Largest title and body sizes (body at 62% of title) whose lines fit the
    /// box, down to a legibility floor; past the floor long lines are cut with an ellipsis.
    /// </summary>
    private static void DrawText(
        PdfPageBuilder page,
        double pageHeight,
        Fonts fonts,
        LabelContent label,
        Box area)
    {
        var lineCount = label.Lines.Count;
        var titleSize = Math.Clamp(area.Height / (1.25 + (lineCount * 0.62 * 1.3)), MinTitleSize, 30);
        double bodySize;
        while (true)
        {
            bodySize = BodySize(titleSize);
            var widest = Math.Max(
                MeasureWidth(page, label.Title, titleSize, fonts.Bold),
                label.Lines.Select(line => MeasureWidth(page, line, bodySize, fonts.Regular)).DefaultIfEmpty(0).Max());
            if (widest <= area.Width || titleSize <= MinTitleSize)
            {
                break;
            }

            titleSize = Math.Max(MinTitleSize, titleSize - 0.5);
        }

        bodySize = BodySize(titleSize);
        var titleLine = titleSize * 1.25;
        var bodyLine = bodySize * 1.3;
        var used = titleLine + (lineCount * bodyLine);
        var y = area.Y + Math.Max(0, (area.Height - used) / 2);

        DrawLine(page, pageHeight, Fit(page, label.Title, titleSize, fonts.Bold, area.Width), titleSize, fonts.Bold, area.X, y);
        y += titleLine;
        foreach (var line in label.Lines)
        {
            if (y + bodyLine > area.Bottom + 0.5)
            {
                break;
            }

            DrawLine(page, pageHeight, Fit(page, line, bodySize, fonts.Regular, area.Width), bodySize, fonts.Regular, area.X, y);
            y += bodyLine;
        }
    }

    private static void DrawLine(
        PdfPageBuilder page,
        double pageHeight,
        string text,
        double fontSize,
        PdfDocumentBuilder.AddedFont font,
        double x,
        double topY)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        var baselineY = pageHeight - topY - (fontSize * 0.85);
        page.AddText(text, fontSize, new PdfPoint(x, baselineY), font);
    }

    private static double BodySize(double titleSize) => Math.Max(titleSize * 0.62, 5);

    private static double MeasureWidth(
        PdfPageBuilder page,
        string text,
        double fontSize,
        PdfDocumentBuilder.AddedFont font)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var letters = page.MeasureText(text, fontSize, new PdfPoint(0, 0), font);
        return letters.Count == 0 ? 0 : letters[^1].EndBaseLine.X - letters[0].StartBaseLine.X;
    }

    private static string Fit(
        PdfPageBuilder page,
        string text,
        double fontSize,
        PdfDocumentBuilder.AddedFont font,
        double width)
    {
        if (MeasureWidth(page, text, fontSize, font) <= width)
        {
            return text;
        }

        var cut = text.Length;
        while (cut > 1 && MeasureWidth(page, text[..cut] + "…", fontSize, font) > width)
        {
            cut--;
        }

        return text[..cut].TrimEnd() + "…";
    }

    private static void DrawQr(PdfPageBuilder page, double pageHeight, string payload, Box area)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;

        // QRCoder pads with a 4-module quiet zone; the label margin supplies the rest.
        var trim = 4 - QrQuietModules;
        var count = matrix.Count - (2 * trim);
        var module = area.Width / count;

        // Neighbouring modules overlap slightly so anti-aliased viewers show no seams between them.
        var bleed = module * 0.06;
        for (var row = 0; row < count; row++)
        {
            var bits = matrix[row + trim];
            var col = 0;
            while (col < count)
            {
                if (!bits[col + trim])
                {
                    col++;
                    continue;
                }

                var run = col;
                while (run < count && bits[run + trim])
                {
                    run++;
                }

                var rectX = area.X + (col * module);
                var rectTop = area.Y + (row * module);
                var rectW = ((run - col) * module) + bleed;
                var rectH = module + bleed;
                page.DrawRectangle(
                    new PdfPoint(rectX, pageHeight - rectTop - rectH),
                    rectW,
                    rectH,
                    lineWidth: 0,
                    fill: true);
                col = run;
            }
        }
    }

    private static byte[] LoadFont(string faceName)
    {
        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream($"MicroFarmManager.Api.Labels.Fonts.{faceName}.ttf")
            ?? throw new InvalidOperationException($"Missing embedded font {faceName}.ttf");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
