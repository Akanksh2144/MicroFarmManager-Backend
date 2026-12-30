using System.Text.Json;
using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ProductGroupRulesTests
{
    private static ProductGroupWrite Honey(params ProductSizeWrite[] sizes) => new()
    {
        Name = " Forest honey ",
        OptionNames = ["Pack size"],
        Sizes = sizes,
    };

    private static ProductSizeWrite Size(string option, decimal? price = 299m) => new() { Options = [option], UnitPrice = price };

    private static Dictionary<string, string[]> Errors(ProductGroupWrite request) => ProductGroupRules.Check(request, out _);

    [Fact]
    public void A_name_and_a_price_are_enough()
    {
        var errors = ProductGroupRules.Check(new ProductGroupWrite { Name = "Forest honey", Sizes = [new() { UnitPrice = 299m }] }, out var draft);

        Assert.Empty(errors);
        Assert.Empty(draft.OptionNames);
        Assert.Null(Assert.Single(draft.Sizes).Option1);
    }

    [Fact]
    public void The_words_come_from_the_formatted_description()
    {
        static ProductGroupWrite With(string text, string? plain = null) => Honey(Size("250 g")) with
        {
            Description = plain,
            DescriptionBody = JsonSerializer.SerializeToElement(new
            {
                type = "doc",
                content = new[] { new { type = "paragraph", content = new[] { new { type = "text", text } } } },
            }),
        };

        Assert.Empty(ProductGroupRules.Check(With("Raw honey", "Something else"), out var draft));
        Assert.Equal("Raw honey", draft.Description);
        Assert.NotNull(draft.DescriptionBody);
        Assert.Equal(["Keep the description to 10,000 characters."], Errors(With(new string('a', 10_001)))["Description"]);

        ProductGroupRules.Check(Honey(Size("250 g")) with { Description = "Plain" }, out var plain);
        Assert.Equal("Plain", plain.Description);
        Assert.Null(plain.DescriptionBody);
    }

    [Fact]
    public void Nothing_filled_in_says_what_to_add()
    {
        var errors = Errors(new ProductGroupWrite());

        Assert.Equal(["Add a name."], errors["Name"]);
        Assert.Equal(["Add a price."], errors["Sizes"]);
    }

    [Fact]
    public void Only_a_hidden_product_can_wait_for_its_price()
    {
        var request = Honey(Size("250 g"), Size("500 g", null));

        Assert.Equal(["Add a price."], Assert.Single(Errors(request)).Value);
        Assert.Contains("Sizes[1].UnitPrice", Errors(request).Keys);
        Assert.Empty(Errors(request with { Status = "hidden" }));
    }

    [Fact]
    public void A_price_above_the_mrp_is_refused_beside_that_size()
    {
        var errors = Errors(Honey(Size("250 g") with { Mrp = 325m }, Size("500 g", 601m) with { Mrp = 600m }));

        Assert.Equal(["The price can't be above the MRP."], errors["Sizes[1].UnitPrice"]);
        Assert.Single(errors);
        Assert.Empty(Errors(Honey(Size("500 g", 600m) with { Mrp = 600m })));
    }

    [Fact]
    public void An_offer_is_below_the_price_and_can_have_one_date_or_none()
    {
        var day = new DateOnly(2027, 1, 10);

        Assert.Empty(Errors(Honey(Size("250 g") with { SalePrice = 249m })));
        Assert.Empty(Errors(Honey(Size("250 g") with { SalePrice = 249m, SaleEndsOn = day })));
        Assert.Contains("Sizes[0].SalePrice", Errors(Honey(Size("250 g") with { SalePrice = 299m })).Keys);
        Assert.Contains("Sizes[0].SalePrice", Errors(Honey(Size("250 g") with { SaleEndsOn = day })).Keys);
        Assert.Contains("Sizes[0].SaleEndsOn", Errors(Honey(Size("250 g") with { SalePrice = 249m, SaleStartsOn = day, SaleEndsOn = day.AddDays(-1) })).Keys);
    }

    [Fact]
    public void The_same_size_twice_is_refused_whatever_its_capitals()
    {
        var errors = Errors(Honey(Size("Large"), Size("large ")));

        Assert.Equal(["large is here twice. Remove one."], errors["Sizes[1].Options"]);
    }

    [Fact]
    public void Sizes_need_a_name_for_how_they_differ()
    {
        Assert.Contains("OptionNames", Errors(new ProductGroupWrite { Name = "Tee", Sizes = [new() { UnitPrice = 1m }, new() { UnitPrice = 2m }] }).Keys);
        Assert.Contains("OptionNames[1]", Errors(new ProductGroupWrite
        {
            Name = "Tee",
            OptionNames = ["Size", "size"],
            Sizes = [new() { Options = ["S", "M"], UnitPrice = 1m }],
        }).Keys);
        Assert.Contains("Sizes[0].Options", Errors(new ProductGroupWrite
        {
            Name = "Tee",
            OptionNames = ["Size", "Colour"],
            Sizes = [new() { Options = ["S"], UnitPrice = 1m }],
        }).Keys);
    }

    [Fact]
    public void Two_sizes_cannot_share_a_sku_or_a_barcode()
    {
        var errors = Errors(Honey(
            Size("250 g") with { Sku = "HNY 1", Barcode = "890 1234" },
            Size("500 g") with { Sku = "hny-1", Barcode = "8901234" }));

        Assert.Equal(["Sizes[1].Barcode", "Sizes[1].Sku"], errors.Keys.Order());
    }

    [Fact]
    public void A_size_named_by_its_amount_knows_its_amount()
    {
        ProductGroupRules.Check(Honey(Size("500g"), Size("2 x 100 g"), Size("Gift box")), out var draft);

        Assert.Equal((500m, "g", (short)1), (draft.Sizes[0].NetAmount, draft.Sizes[0].NetUnit!, draft.Sizes[0].PackCount));
        Assert.Equal((100m, "g", (short)2), (draft.Sizes[1].NetAmount, draft.Sizes[1].NetUnit!, draft.Sizes[1].PackCount));
        Assert.Null(draft.Sizes[2].NetAmount);
        Assert.Null(draft.Sizes[2].NetUnit);
    }

    [Fact]
    public void Food_details_come_from_lists_and_drinks_count_by_the_millilitre()
    {
        var juice = Honey(Size("250 ml")) with { Food = new ProductFoodDetails { EnergyKcal = 45, Allergens = [] } };
        ProductGroupRules.Check(juice, out var draft);
        Assert.Equal("100ml", draft.Food!.NutritionBasis);
        Assert.Empty(draft.Food.Allergens!);

        var errors = Errors(Honey(Size("250 g")) with
        {
            Food = new ProductFoodDetails { VegMark = "green", Allergens = ["peanut butter"], ProteinG = 101 },
        });
        Assert.Equal(["Food.Allergens", "Food.ProteinG", "Food.VegMark"], errors.Keys.Order());
    }

    [Fact]
    public void Too_many_sizes_are_refused() =>
        Assert.Contains("Sizes", Errors(Honey(Enumerable.Range(1, 101).Select(n => Size($"{n} g")).ToArray())).Keys);

    [Theory]
    [InlineData("500g", 500, "g", 1)]
    [InlineData("1.5 KG", 1.5, "kg", 1)]
    [InlineData("1,500 gms", 1500, "g", 1)]
    [InlineData("250 ml", 250, "ml", 1)]
    [InlineData("1 Litre", 1, "l", 1)]
    [InlineData("2 x 100 g", 100, "g", 2)]
    [InlineData("6 pcs", 6, "piece", 1)]
    [InlineData("Pack of 12", 12, "piece", 1)]
    public void Amounts_are_read_the_way_people_type_them(string text, double amount, string unit, int packs)
    {
        Assert.True(ProductAmounts.TryRead(text, out var readAmount, out var readUnit, out var readPacks));
        Assert.Equal(((decimal)amount, unit, (short)packs), (readAmount, readUnit, readPacks));
    }

    [Theory]
    [InlineData("Large")]
    [InlineData("M")]
    [InlineData("32 GB")]
    [InlineData("0 g")]
    [InlineData("Red")]
    [InlineData("")]
    public void Other_words_are_not_amounts(string text) => Assert.False(ProductAmounts.TryRead(text, out _, out _, out _));

    [Theory]
    [InlineData(500, "g", 1, "500 g")]
    [InlineData(1.5, "kg", 1, "1.5 kg")]
    [InlineData(1, "l", 1, "1 litre")]
    [InlineData(100, "g", 2, "2 x 100 g")]
    [InlineData(6, "piece", 1, "6 pieces")]
    public void Amounts_are_written_for_people(double amount, string unit, int packs, string expected) =>
        Assert.Equal(expected, ProductAmounts.Label((decimal)amount, unit, (short)packs));

    [Fact]
    public void Weights_read_the_way_the_database_writes_them()
    {
        Assert.Equal("Regular", ProductAmounts.WeightLabel(null));
        Assert.Equal("100 g", ProductAmounts.WeightLabel(100.00m));
        Assert.Equal("1.5 kg", ProductAmounts.WeightLabel(1500.00m));
        Assert.Equal("500", ProductAmounts.Tidy(500.000m).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Skus_say_the_name_and_the_size_and_always_exist()
    {
        Assert.Equal("forest-honey-500-g", ProductGroupWriter.SkuFor("Forest honey", "500 g", null, null));
        Assert.Equal("cotton-tee-m-red", ProductGroupWriter.SkuFor("Cotton tee", "M", "Red", null));
        Assert.EndsWith("-500-g", ProductGroupWriter.SkuFor(new string('a', 150), "500 g"));
        Assert.True(ProductGroupWriter.SkuFor(new string('a', 150), "500 g").Length <= 45);

        var telugu = ProductGroupWriter.SkuFor("తేనె", "500 g");
        Assert.Matches("^p-[0-9a-f]{6}-500-g$", telugu);
        Assert.True(EndpointHelpers.IsValidCode(ProductGroupWriter.SkuFor("తేనె", "పెద్దది")));
    }

    [Theory]
    [InlineData("Forest honey, 500 g", null)]
    [InlineData("Wild honey, 500 g", "Wild honey")]
    [InlineData("Wild honey", "Wild honey")]
    [InlineData("Honey, raw", "Honey, raw")]
    [InlineData("Forest honey,", "Forest honey")]
    [InlineData("Forest honey,, 500 g", "Forest honey")]
    [InlineData(null, null)]
    public void A_name_typed_on_one_size_renames_the_product(string? typed, string? expected) =>
        Assert.Equal(expected, ProductEndpoints.ProductNameFrom(typed, "Forest honey, 500 g", "500 g"));
}
