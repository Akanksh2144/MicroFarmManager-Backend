using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ShopItemMatcherTests
{
    private static readonly Guid Honey = Guid.NewGuid();
    private static readonly Guid BigHoney = Guid.NewGuid();
    private static readonly Guid Turmeric = Guid.NewGuid();

    private static readonly SizeToMatch[] Sizes =
    [
        new(Honey, "Forest honey", "500 g", "fh-500", "8901234567890", null),
        new(BigHoney, "Forest honey", "1 kg", "fh-1000", null, null),
        new(Turmeric, "Turmeric", null, "turmeric-9", null, "100 g"),
    ];

    private static ShopItemToMatch Item(string id, string title, string? size = null, string? sku = null, string? barcode = null) =>
        new(id, ShopifyOrder.LineKey(sku, id, title), title, size, sku, barcode);

    private static IReadOnlyList<SureMatch> Sure(ShopItemToMatch[] items, IReadOnlySet<Guid>? taken = null, Dictionary<string, Guid>? before = null, params string[] closed) =>
        ShopItemMatcher.Sure(items, items.Select(i => i.VariantId).Except(closed).ToHashSet(), Sizes, taken ?? new HashSet<Guid>(), before ?? []);

    [Theory]
    [InlineData("FH-500")]
    [InlineData(" fh 500 ")]
    public void TheSameSkuOnEachSideIsSure(string sku) =>
        Assert.Equal([new SureMatch("1", Honey, LinkedBy.Sku)], Sure([Item("1", "Something else entirely", sku: sku)]));

    [Fact]
    public void ASkuThatTwoStoreItemsShareIsNeverSure() =>
        Assert.Empty(Sure([Item("1", "Forest honey", "500 g", "FH-500"), Item("2", "Gift box", null, "fh-500")]));

    [Fact]
    public void ASkuStaysSharedWhenOneOfTheTwoIsSkipped() =>
        Assert.Empty(Sure([Item("1", "Forest honey", "500 g", "FH-500"), Item("2", "Gift box", null, "fh-500")], closed: "2"));

    [Fact]
    public void ABarcodeIsSureWhenTheSkuSaysNothing() =>
        Assert.Equal([new SureMatch("1", Honey, LinkedBy.Barcode)], Sure([Item("1", "Honey", sku: "OLD-1", barcode: "8901234567890")]));

    [Fact]
    public void ASkuAndABarcodeThatDisagreeNeedAPerson() =>
        Assert.Empty(Sure([Item("1", "Honey", sku: "FH-1000", barcode: "8901234567890")]));

    [Fact]
    public void WhatItWasBeforeWinsOverItsSku() =>
        Assert.Equal(
            [new SureMatch("1", Turmeric, LinkedBy.Before)],
            Sure([Item("1", "Honey", sku: "FH-500")], before: new() { ["fh-500"] = Turmeric }));

    [Fact]
    public void AnItemWithoutASkuIsKnownByItsNumber() =>
        Assert.Equal([new SureMatch("77", Honey, LinkedBy.Before)], Sure([Item("77", "Honey")], before: new() { ["variant-77"] = Honey }));

    [Fact]
    public void ASizeIsNeverTwoItems()
    {
        Assert.Empty(Sure([Item("1", "Forest honey", sku: "FH-500")], taken: new HashSet<Guid> { Honey }));
        Assert.Equal(
            [new SureMatch("1", Honey, LinkedBy.Before)],
            Sure([Item("1", "Honey"), Item("2", "Forest honey", sku: "FH-500")], before: new() { ["variant-1"] = Honey }));
    }

    [Fact]
    public void WhatAPersonDecidedIsLeftAlone() =>
        Assert.Empty(Sure([Item("1", "Forest honey", "500 g", "FH-500")], closed: "1"));

    [Theory]
    [InlineData("Forest Honey", "500gm", "500 g")]
    [InlineData("Forest Honey - 500 grams", null, "500 g")]
    [InlineData("Raw forest honey", "1000 g", "1 kg")]
    public void ANameWithTheSameAmountIsOffered(string title, string? size, string label) =>
        Assert.Equal(label, ShopItemMatcher.Alike(Item("1", title, size), Sizes)?.Label);

    [Theory]
    [InlineData("Forest honey", "250 g")]
    [InlineData("Forest honey", null)]
    [InlineData("Gift box", null)]
    public void NothingIsOfferedWhenTheAmountOrTheNameIsOff(string title, string? size) =>
        Assert.Null(ShopItemMatcher.Alike(Item("1", title, size), Sizes));

    [Fact]
    public void TheAmountCanComeFromWhatThePackHolds()
    {
        Assert.Equal(Turmeric, ShopItemMatcher.Alike(Item("1", "Turmeric powder", "100 g"), Sizes)?.Id);
        Assert.Null(ShopItemMatcher.Alike(Item("1", "Turmeric powder", "200 g"), Sizes));
    }

    [Fact]
    public void TeluguNamesAreCompared()
    {
        var oil = new SizeToMatch(Guid.NewGuid(), "నువ్వుల నూనె", "1 L", "oil-1", null, null);
        Assert.Equal(oil, ShopItemMatcher.Alike(Item("1", "నువ్వుల నూనె", "1 litre"), [.. Sizes, oil]));
    }
}
