using QRCoder;
using QuestPDF.Drawing;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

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
    private const float PointsPerInch = 72f;
    private const float MinTitleSize = 8f;
    private const string FontFamily = "Inter";
    private static readonly string GuideColor = "#BEBEBE";

    static LabelPdf()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        RegisterFont("Inter-400");
        RegisterFont("Inter-700");
    }

    public static byte[] Render(IReadOnlyList<LabelContent> labels, LabelLayout layout, bool onePerPage, SheetSize sheet)
    {
        var (widthIn, heightIn) = LabelOptions.Sizes[layout.Size];
        var width = (float)(widthIn * PointsPerInch);
        var height = (float)(heightIn * PointsPerInch);

        return Document.Create(container =>
        {
            if (onePerPage)
            {
                if (labels.Count == 0)
                {
                    container.Page(page => page.Size(width, height));
                    return;
                }

                foreach (var label in labels)
                {
                    container.Page(page =>
                    {
                        page.Size(width, height);
                        page.Content().Element(e => ComposeLabel(e, label, layout, width, height));
                    });
                }

                return;
            }

            var (pageWidth, pageHeight) = sheet == SheetSize.A4
                ? (595f, 842f)
                : (612f, 792f);
            const float margin = 0.4f * PointsPerInch;
            const float gap = 0.1f * PointsPerInch;
            var columns = Math.Max(1, (int)((pageWidth - (2 * margin) + gap) / (width + gap)));
            var rows = Math.Max(1, (int)((pageHeight - (2 * margin) + gap) / (height + gap)));
            var perPage = columns * rows;
            var gridWidth = (columns * width) + ((columns - 1) * gap);

            if (labels.Count == 0)
            {
                container.Page(page => page.Size(pageWidth, pageHeight));
                return;
            }

            for (var start = 0; start < labels.Count; start += perPage)
            {
                container.Page(page =>
                {
                    page.Size(pageWidth, pageHeight);
                    page.Content()
                        .PaddingVertical(margin)
                        .AlignCenter()
                        .Width(gridWidth)
                        .Column(col =>
                        {
                            col.Spacing(gap);
                            for (var rowIndex = 0; rowIndex < rows; rowIndex++)
                            {
                                var rowStart = start + (rowIndex * columns);
                                if (rowStart >= labels.Count)
                                {
                                    break;
                                }

                                col.Item().Row(row =>
                                {
                                    row.Spacing(gap);
                                    for (var columnIndex = 0; columnIndex < columns; columnIndex++)
                                    {
                                        var index = rowStart + columnIndex;
                                        if (index >= labels.Count)
                                        {
                                            break;
                                        }

                                        row.ConstantItem(width)
                                            .Height(height)
                                            .Border(0.5f)
                                            .BorderColor(GuideColor)
                                            .Element(e => ComposeLabel(e, labels[index], layout, width, height));
                                    }
                                });
                            }
                        });
                });
            }
        }).GeneratePdf();
    }

    private static void ComposeLabel(IContainer container, LabelContent label, LabelLayout layout, float boxWidth, float boxHeight)
    {
        var pad = Math.Max(4f, boxHeight * 0.06f);
        var showQr = layout.Content != "text" && !string.IsNullOrEmpty(label.QrPayload);
        var showText = layout.Content != "qr" || !showQr;
        var innerWidth = boxWidth - (2 * pad);
        var innerHeight = boxHeight - (2 * pad);

        container.Padding(pad).Element(inner =>
        {
            if (showQr && !showText)
            {
                var side = Math.Min(innerWidth, innerHeight);
                inner.AlignCenter().AlignMiddle().Width(side).Height(side).Image(QrPng(label.QrPayload!));
                return;
            }

            if (showQr)
            {
                var side = Math.Min(innerHeight, innerWidth * 0.45f);
                var gutter = pad * 0.75f;
                inner.Row(row =>
                {
                    row.ConstantItem(side)
                        .Height(side)
                        .AlignMiddle()
                        .Image(QrPng(label.QrPayload!));
                    row.ConstantItem(gutter);
                    row.RelativeItem()
                        .AlignMiddle()
                        .Element(e => ComposeText(e, label, innerWidth - side - gutter, innerHeight));
                });
                return;
            }

            inner.AlignMiddle().Element(e => ComposeText(e, label, innerWidth, innerHeight));
        });
    }

    /// <summary>
    /// Largest title and body sizes (body at 62% of title) that fit the box height;
    /// long lines are clamped to one line with an ellipsis.
    /// </summary>
    private static void ComposeText(IContainer container, LabelContent label, float areaWidth, float areaHeight)
    {
        var lineCount = label.Lines.Count;
        var titleSize = Math.Clamp(areaHeight / (1.25f + (lineCount * 0.62f * 1.3f)), MinTitleSize, 30f);
        var bodySize = Math.Max(titleSize * 0.62f, 5f);
        var titleLine = titleSize * 1.25f;
        var bodyLine = bodySize * 1.3f;

        container.Width(areaWidth).Column(col =>
        {
            col.Item()
                .Height(titleLine)
                .AlignMiddle()
                .Text(label.Title)
                .FontFamily(FontFamily)
                .Bold()
                .FontSize(titleSize)
                .FontColor(Colors.Black)
                .ClampLines(1);

            foreach (var line in label.Lines)
            {
                col.Item()
                    .Height(bodyLine)
                    .AlignMiddle()
                    .Text(line)
                    .FontFamily(FontFamily)
                    .FontSize(bodySize)
                    .FontColor(Colors.Black)
                    .ClampLines(1);
            }
        });
    }

    private static byte[] QrPng(string payload)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
        // Quiet zone comes from the label padding; keep modules dense in the QR box.
        return new PngByteQRCode(data).GetGraphic(pixelsPerModule: 8, drawQuietZones: false);
    }

    private static void RegisterFont(string faceName) =>
        FontManager.RegisterFontFromEmbeddedResource(
            typeof(LabelPdf).Assembly,
            $"MicroFarmManager.Api.Labels.Fonts.{faceName}.ttf");
}
