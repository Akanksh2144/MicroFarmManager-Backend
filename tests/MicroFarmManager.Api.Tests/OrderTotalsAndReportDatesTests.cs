using MicroFarmManager.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OrderTotalsAndReportDatesTests
{
    [Theory]
    [InlineData(5, 3.11, 0.16, 3.26)]
    [InlineData(12, 3.11, 0.37, 3.48)]
    [InlineData(18, 3.11, 0.56, 3.66)]
    public void Line_amounts_match_the_generated_columns(double taxRate, double subtotal, double tax, double total)
    {
        var line = OrderAmounts.Line(3, 1.15m, (decimal)taxRate, 10m);

        Assert.Equal(3.45m, line.Gross);
        Assert.Equal((decimal)subtotal, line.Subtotal);
        Assert.Equal((decimal)tax, line.Tax);
        Assert.Equal((decimal)total, line.Total);
    }

    [Fact]
    public void Header_equals_the_sum_of_its_lines()
    {
        var lines = new[] { 5m, 12m, 18m }.Select(rate => OrderAmounts.Line(3, 1.15m, rate, 10m)).ToList();

        var header = OrderAmounts.Header(lines);

        Assert.Equal(10.35m, header.Subtotal);
        Assert.Equal(1.02m, header.Discount);
        Assert.Equal(lines.Sum(l => l.Subtotal), header.Subtotal - header.Discount);
        Assert.Equal(lines.Sum(l => l.Tax), header.Tax);
        Assert.Equal(lines.Sum(l => l.Total), header.Total);
        Assert.Equal(10.40m, header.Total);
    }

    [Fact]
    public void A_delivery_fee_line_adds_the_fee_once_untaxed_and_undiscounted()
    {
        var products = new[] { OrderAmounts.Line(4, 150m, 5m, 10m) };
        var fee = OrderAmounts.DeliveryFee(49.995m);

        var header = OrderAmounts.Header([.. products, fee]);
        var withoutFee = OrderAmounts.Header(products);

        Assert.Equal(new OrderLineAmounts(50m, 0m, 0m, 50m, 50m, 0m, 50m), fee);
        Assert.Equal(withoutFee.Total + 50m, header.Total);
        Assert.Equal(withoutFee.Subtotal + 50m, header.Subtotal);
        Assert.Equal(withoutFee.Discount, header.Discount);
        Assert.Equal(withoutFee.Tax, header.Tax);
    }

    [Fact]
    public void A_delivery_fee_an_online_store_taxed_keeps_that_tax_inside_it()
    {
        var fee = OrderAmounts.DeliveryFee(59m, 18m);

        Assert.Equal((59m, 9m, 50m, true), (fee.Total, fee.Tax, fee.Subtotal, fee.PriceIncludesTax));
        Assert.Equal((59m, 9m, 0m), (OrderAmounts.Header([fee]).Total, OrderAmounts.Header([fee]).TaxIncluded, OrderAmounts.Header([fee]).TaxOnTop));
    }

    [Fact]
    public void Gst_inside_the_price_is_taken_out_of_it_not_added()
    {
        var inside = OrderAmounts.Line(3, 499m, 5m, 10m, priceIncludesTax: true);
        Assert.Equal((1347.30m, 64.16m, 1283.14m), (inside.Total, inside.Tax, inside.Subtotal));

        var onTop = OrderAmounts.Line(3, 499m, 5m, 10m);
        Assert.Equal((1414.67m, 67.37m, 1347.30m), (onTop.Total, onTop.Tax, onTop.Subtotal));
    }

    [Fact]
    public void A_shopper_sees_prices_that_add_up_whichever_way_gst_works()
    {
        var header = OrderAmounts.Header(
        [
            OrderAmounts.Line(3, 499m, 5m, 10m, priceIncludesTax: true),
            OrderAmounts.Line(2, 100m, 18m, 0m),
            OrderAmounts.DeliveryFee(40m),
        ]);

        Assert.Equal(1737m, header.Shown);
        Assert.Equal(64.16m, header.TaxIncluded);
        Assert.Equal(36m, header.TaxOnTop);
        Assert.Equal(header.Total, header.Shown - header.Discount + header.TaxOnTop);
        Assert.Equal(header.Total, header.Subtotal - header.Discount + header.Tax);
        Assert.Equal(1623.30m, header.Total);
    }

    [Fact]
    public void Inputs_are_rounded_to_their_column_scale_first()
    {
        var line = OrderAmounts.Line(2, 1.005m, 7.125m, 0.123456785m);

        Assert.Equal(1.01m, line.UnitPrice);
        Assert.Equal(7.13m, line.TaxRatePercent);
        Assert.Equal(0.12345679m, line.DiscountPercent);
        Assert.Equal(2.02m, line.Gross);
        Assert.Equal(2.02m, line.Subtotal);
        Assert.Equal(0.14m, line.Tax);
        Assert.Equal(2.16m, line.Total);
    }

    [Fact]
    public void Report_period_defaults_to_the_last_90_days()
    {
        var today = new DateOnly(2026, 9, 30);

        var (from, to, error) = ReportDates.Resolve(null, null, today);

        Assert.Null(error);
        Assert.Equal(today, to);
        Assert.Equal(90, to.DayNumber - from.DayNumber + 1);
    }

    [Fact]
    public void Report_period_with_only_a_start_ends_today()
    {
        var (from, to, error) = ReportDates.Resolve(new DateOnly(2026, 1, 1), null, new DateOnly(2026, 9, 30));

        Assert.Null(error);
        Assert.Equal(new DateOnly(2026, 1, 1), from);
        Assert.Equal(new DateOnly(2026, 9, 30), to);
    }

    [Fact]
    public void Report_period_of_a_leap_year_is_allowed_but_longer_is_rejected()
    {
        Assert.Null(ReportDates.Resolve(new DateOnly(2028, 1, 1), new DateOnly(2028, 12, 31), default).Error);
        Assert.Null(ReportDates.Resolve(new DateOnly(2027, 1, 1), new DateOnly(2028, 1, 1), default).Error);
        Assert.NotNull(ReportDates.Resolve(new DateOnly(2027, 1, 1), new DateOnly(2028, 1, 2), default).Error);
        Assert.NotNull(ReportDates.Resolve(new DateOnly(2026, 2, 1), new DateOnly(2026, 1, 1), default).Error);
    }

    [Fact]
    public void Truncate_drops_the_probe_row_and_flags_the_response()
    {
        var http = new DefaultHttpContext();

        var rows = EndpointPaging.Truncate(http, [1, 2, 3], 2);

        Assert.Equal([1, 2], rows);
        Assert.Equal("true", http.Response.Headers[EndpointPaging.TruncatedHeader].ToString());
    }

    [Fact]
    public void Truncate_leaves_short_lists_alone()
    {
        var http = new DefaultHttpContext();

        Assert.Equal([1, 2], EndpointPaging.Truncate(http, [1, 2], 2));
        Assert.False(http.Response.Headers.ContainsKey(EndpointPaging.TruncatedHeader));
    }
}
