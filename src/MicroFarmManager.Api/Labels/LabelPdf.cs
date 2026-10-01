using System.Reflection;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using QRCoder;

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
    private const string FontFamily = "Inter";
    private const int QrQuietModules = 2;
    private const double MinTitleSize = 8;

    static LabelPdf()
    {
        GlobalFontSettings.FontResolver ??= new InterFontResolver();
    }

    public static byte[] Render(IReadOnlyList<LabelContent> labels, LabelLayout layout, bool onePerPage, SheetSize sheet)
    {
        var (widthIn, heightIn) = LabelOptions.Sizes[layout.Size];
        var width = widthIn * PointsPerInch;
        var height = heightIn * PointsPerInch;

        using var document = new PdfDocument();
        document.Info.Title = "Labels";

        if (onePerPage)
        {
            foreach (var label in labels)
            {
                var page = document.AddPage();
                page.Width = XUnit.FromPoint(width);
                page.Height = XUnit.FromPoint(height);
                using var gfx = XGraphics.FromPdfPage(page);
                Draw(gfx, label, layout, new XRect(0, 0, width, height));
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
            var guide = new XPen(XColor.FromArgb(190, 190, 190), 0.5) { DashStyle = XDashStyle.Dash };

            for (var start = 0; start < labels.Count; start += perPage)
            {
                var page = document.AddPage();
                page.Width = XUnit.FromPoint(pageWidth);
                page.Height = XUnit.FromPoint(pageHeight);
                using var gfx = XGraphics.FromPdfPage(page);
                for (var i = 0; i < perPage && start + i < labels.Count; i++)
                {
                    var cell = new XRect(
                        left + (i % columns * (width + gap)),
                        margin + (i / columns * (height + gap)),
                        width,
                        height);
                    gfx.DrawRectangle(guide, cell);
                    Draw(gfx, labels[start + i], layout, cell);
                }
            }
        }

        if (document.PageCount == 0)
        {
            document.AddPage();
        }

        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }

    private static void Draw(XGraphics gfx, LabelContent label, LabelLayout layout, XRect box)
    {
        var pad = Math.Max(4, box.Height * 0.06);
        var inner = new XRect(box.X + pad, box.Y + pad, box.Width - (2 * pad), box.Height - (2 * pad));
        var showQr = layout.Content != "text" && !string.IsNullOrEmpty(label.QrPayload);
        var showText = layout.Content != "qr" || !showQr;

        if (showQr && !showText)
        {
            var side = Math.Min(inner.Width, inner.Height);
            DrawQr(gfx, label.QrPayload!, new XRect(inner.X + ((inner.Width - side) / 2), inner.Y + ((inner.Height - side) / 2), side, side));
            return;
        }

        var textArea = inner;
        if (showQr)
        {
            var side = Math.Min(inner.Height, inner.Width * 0.45);
            DrawQr(gfx, label.QrPayload!, new XRect(inner.X, inner.Y + ((inner.Height - side) / 2), side, side));
            var gutter = pad * 0.75;
            textArea = new XRect(inner.X + side + gutter, inner.Y, inner.Width - side - gutter, inner.Height);
        }

        DrawText(gfx, label, textArea);
    }

    /// <summary>
    /// Largest title and body sizes (body at 62% of title) whose lines fit the
    /// box, down to a legibility floor; past the floor long lines are cut with an ellipsis.
    /// </summary>
    private static void DrawText(XGraphics gfx, LabelContent label, XRect area)
    {
        var lineCount = label.Lines.Count;
        var titleSize = Math.Clamp(area.Height / (1.25 + (lineCount * 0.62 * 1.3)), MinTitleSize, 30);
        XFont title, body;
        while (true)
        {
            title = new XFont(FontFamily, titleSize, XFontStyleEx.Bold);
            body = new XFont(FontFamily, BodySize(titleSize), XFontStyleEx.Regular);
            var widest = Math.Max(
                gfx.MeasureString(label.Title, title).Width,
                label.Lines.Select(line => gfx.MeasureString(line, body).Width).DefaultIfEmpty(0).Max());
            if (widest <= area.Width || titleSize <= MinTitleSize)
            {
                break;
            }

            titleSize = Math.Max(MinTitleSize, titleSize - 0.5);
        }

        var bodySize = BodySize(titleSize);
        var titleLine = titleSize * 1.25;
        var bodyLine = bodySize * 1.3;
        var used = titleLine + (lineCount * bodyLine);
        var y = area.Y + Math.Max(0, (area.Height - used) / 2);

        gfx.DrawString(Fit(gfx, label.Title, title, area.Width), title, XBrushes.Black, new XRect(area.X, y, area.Width, titleLine), XStringFormats.TopLeft);
        y += titleLine;
        foreach (var line in label.Lines)
        {
            if (y + bodyLine > area.Bottom + 0.5)
            {
                break;
            }

            gfx.DrawString(Fit(gfx, line, body, area.Width), body, XBrushes.Black, new XRect(area.X, y, area.Width, bodyLine), XStringFormats.TopLeft);
            y += bodyLine;
        }
    }

    private static double BodySize(double titleSize) => Math.Max(titleSize * 0.62, 5);

    private static string Fit(XGraphics gfx, string text, XFont font, double width)
    {
        if (gfx.MeasureString(text, font).Width <= width)
        {
            return text;
        }

        var cut = text.Length;
        while (cut > 1 && gfx.MeasureString(text[..cut] + "…", font).Width > width)
        {
            cut--;
        }

        return text[..cut].TrimEnd() + "…";
    }

    private static void DrawQr(XGraphics gfx, string payload, XRect area)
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
        var path = new XGraphicsPath { FillMode = XFillMode.Winding };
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

                path.AddRectangle(area.X + (col * module), area.Y + (row * module), ((run - col) * module) + bleed, module + bleed);
                col = run;
            }
        }

        gfx.DrawPath(XBrushes.Black, path);
    }

    private sealed class InterFontResolver : IFontResolver
    {
        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic) =>
            new(bold ? "Inter-700" : "Inter-400");

        public byte[]? GetFont(string faceName)
        {
            using var stream = Assembly.GetExecutingAssembly()
                .GetManifestResourceStream($"MicroFarmManager.Api.Labels.Fonts.{faceName}.ttf");
            if (stream is null)
            {
                return null;
            }

            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }
}
