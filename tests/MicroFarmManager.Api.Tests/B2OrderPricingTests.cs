using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class B2OrderPricingTests
{
    private static readonly ProductPricing Product =
        new(Guid.NewGuid(), " Pea Shoots ", " PEA-100 ", 4.50m, 7.5m, "USD", true);

    private static CreateOrderLineItem Line(decimal? unitPrice = null, decimal? taxRate = null) =>
        new() { ProductId = Product.Id, QuantityOrdered = 3, UnitPrice = unitPrice, TaxRatePercent = taxRate };

    [Fact]
    public void Line_without_price_takes_product_price_tax_name_and_sku()
    {
        var result = OrderLinePricing.Resolve(Line(), Product, "USD", canOverride: false);

        Assert.Null(result.Error);
        Assert.Equal(new PricedOrderLine("Pea Shoots", "PEA-100", 4.50m, 7.5m), result.Line);
    }

    [Fact]
    public void Sending_the_product_price_is_not_an_override()
    {
        var result = OrderLinePricing.Resolve(Line(4.50m, 7.5m), Product, "usd", canOverride: false);

        Assert.NotNull(result.Line);
    }

    [Fact]
    public void Price_override_without_orders_edit_is_forbidden()
    {
        var result = OrderLinePricing.Resolve(Line(3.00m), Product, "USD", canOverride: false);

        Assert.Null(result.Line);
        Assert.True(result.Forbidden);
    }

    [Fact]
    public void Tax_override_without_orders_edit_is_forbidden()
    {
        Assert.True(OrderLinePricing.Resolve(Line(taxRate: 0m), Product, "USD", canOverride: false).Forbidden);
    }

    [Fact]
    public void Price_override_with_orders_edit_is_used()
    {
        var result = OrderLinePricing.Resolve(Line(3.00m, 0m), Product, "USD", canOverride: true);

        Assert.Equal(3.00m, result.Line?.UnitPrice);
        Assert.Equal(0m, result.Line?.TaxRatePercent);
    }

    [Fact]
    public void Other_currency_product_needs_an_explicit_price()
    {
        var missing = OrderLinePricing.Resolve(Line(), Product, "EUR", canOverride: true);
        Assert.NotNull(missing.Error);
        Assert.False(missing.Forbidden);

        Assert.True(OrderLinePricing.Resolve(Line(4.10m), Product, "EUR", canOverride: false).Forbidden);
        Assert.Equal(4.10m, OrderLinePricing.Resolve(Line(4.10m), Product, "EUR", canOverride: true).Line?.UnitPrice);
    }

    [Theory]
    [InlineData(-1.0, null)]
    [InlineData(null, -0.1)]
    [InlineData(null, 100.5)]
    public void Invalid_price_or_tax_is_a_validation_error(double? unitPrice, double? taxRate)
    {
        var result = OrderLinePricing.Resolve(
            Line((decimal?)unitPrice, (decimal?)taxRate), Product, "USD", canOverride: true);

        Assert.NotNull(result.Error);
        Assert.False(result.Forbidden);
    }

    [Fact]
    public void Missing_or_inactive_product_is_a_validation_error()
    {
        Assert.NotNull(OrderLinePricing.Resolve(Line(), null, "USD", true).Error);
        Assert.NotNull(OrderLinePricing.Resolve(Line(), Product with { IsActive = false }, "USD", true).Error);
    }

    [Fact]
    public void Default_facility_prefers_primary_then_oldest()
    {
        var oldest = new FacilityCandidate(Guid.NewGuid(), false, DateTimeOffset.Parse("2025-01-01T00:00:00Z"));
        var newer = new FacilityCandidate(Guid.NewGuid(), false, DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var primary = new FacilityCandidate(Guid.NewGuid(), true, DateTimeOffset.Parse("2026-06-01T00:00:00Z"));

        Assert.Equal(primary.Id, DefaultFacility.Pick([oldest, newer, primary], FacilityAccessScope.Everything));
        Assert.Equal(oldest.Id, DefaultFacility.Pick([newer, oldest], FacilityAccessScope.Everything));
    }

    [Fact]
    public void Default_facility_only_picks_facilities_the_caller_can_access()
    {
        var primary = new FacilityCandidate(Guid.NewGuid(), true, DateTimeOffset.Parse("2025-01-01T00:00:00Z"));
        var other = new FacilityCandidate(Guid.NewGuid(), false, DateTimeOffset.Parse("2025-02-01T00:00:00Z"));

        Assert.Equal(other.Id, DefaultFacility.Pick([primary, other], new FacilityAccessScope(false, [other.Id])));
        Assert.Null(DefaultFacility.Pick([primary, other], FacilityAccessScope.Nothing));
    }
}
