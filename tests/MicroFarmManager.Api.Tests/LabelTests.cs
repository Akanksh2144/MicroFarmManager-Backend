using System.Text;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Labels;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class LabelTests
{
    [Fact]
    public void ApplyKeepsFieldsInPrintOrderAndDropsDuplicates()
    {
        var (layout, error) = LabelOptions.Apply(
            LabelKind.Tray,
            new LabelLayoutInput("QR", "Small", ["harvest", "batch", "HARVEST"]),
            LabelOptions.Defaults.Tray);

        Assert.Null(error);
        Assert.Equal("qr", layout.Content);
        Assert.Equal("small", layout.Size);
        Assert.Equal(["batch", "harvest"], layout.Fields);
    }

    [Fact]
    public void CopiesMatchCountDefaultsOnAndKeepsTheFallbackWhenOmitted()
    {
        Assert.True(LabelOptions.Defaults.Tray.CopiesMatchCount);

        var (off, _) = LabelOptions.Apply(LabelKind.Tray, new LabelLayoutInput(null, null, ["location"], CopiesMatchCount: false), LabelOptions.Defaults.Tray);
        Assert.False(off.CopiesMatchCount);
        Assert.Equal(["location"], off.Fields);

        var (kept, _) = LabelOptions.Apply(LabelKind.Tray, new LabelLayoutInput("text", null, null), off);
        Assert.False(kept.CopiesMatchCount);
    }

    [Theory]
    [InlineData("hologram", null, null)]
    [InlineData(null, "poster", null)]
    [InlineData(null, null, "best_by")]
    public void ApplyRejectsChoicesOutsideTheFixedSet(string? content, string? size, string? field)
    {
        var (layout, error) = LabelOptions.Apply(
            LabelKind.Tray,
            new LabelLayoutInput(content, size, field is null ? null : [field]),
            LabelOptions.Defaults.Tray);

        Assert.NotNull(error);
        Assert.Same(LabelOptions.Defaults.Tray, layout);
    }

    [Fact]
    public void SanitizeFallsBackPerKindSoStoredJunkStillPrints()
    {
        var settings = LabelOptions.Sanitize(new LabelSettingsInput(
            new LabelLayoutInput("text", "giant", null),
            new LabelLayoutInput(null, "large", ["lot"]),
            OnePerPage: false));

        Assert.Same(LabelOptions.Defaults.Tray, settings.Tray);
        Assert.Equal(new[] { "lot" }, settings.Pack.Fields);
        Assert.Equal("large", settings.Pack.Size);
        Assert.False(settings.OnePerPage);
    }

    [Fact]
    public void OnePerPageMakesOneLabelSizedPagePerLabel()
    {
        var labels = Enumerable.Range(1, 3)
            .Select(i => new LabelContent("Sunflower", [$"Tray {i} of 3", "Harvest Oct 9"], "https://app.example.com/b/MFM-1"))
            .ToList();

        var pdf = LabelPdf.Render(labels, new LabelLayout("qr_text", "medium", ["trays"]), onePerPage: true, SheetSize.Letter);

        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        Assert.Equal(3, PageCount(pdf));
        var mediaBox = Regex.Match(Encoding.ASCII.GetString(pdf), @"/MediaBox\s*\[([^\]]*)\]").Groups[1].Value;
        Assert.Equal([0, 0, 216, 144], mediaBox.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(double.Parse));
    }

    [Fact]
    public void SheetsTileLabelsAcrossPages()
    {
        // 2x1in on Letter with 0.4in margins and 0.1in gaps: 3 columns x 10 rows.
        var labels = Enumerable.Range(1, 31)
            .Select(i => new LabelContent("Pea shoots with a very long recipe name that cannot fit", ["Lot P-1"], null))
            .ToList();

        var pdf = LabelPdf.Render(labels, new LabelLayout("qr_text", "small", ["lot"]), onePerPage: false, SheetSize.Letter);

        Assert.Equal(2, PageCount(pdf));
    }

    private static int PageCount(byte[] pdf) =>
        Regex.Matches(Encoding.ASCII.GetString(pdf), @"/Type\s*/Page(?![s\w])").Count;
}
