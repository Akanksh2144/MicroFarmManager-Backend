using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;

namespace MicroFarmManager.Api.Orders;

/// <summary>What a brand is for GST, as <c>organizations.gst_type</c>.</summary>
internal static class GstTypes
{
    public const string Registered = "registered";
    public const string Composition = "composition";
    public const string Unregistered = "unregistered";

    public static readonly string[] All = [Registered, Composition, Unregistered];

    /// <summary>What <paramref name="organizationId"/> said it is. Null until it does.</summary>
    public static async Task<string?> OfAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("select gst_type from public.organizations where id = @id", conn, tx);
        command.Parameters.AddWithValue("id", organizationId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }
}

/// <summary>What a bill is called by law, as <c>invoices.bill_type</c>.</summary>
internal static class BillTypes
{
    public const string TaxInvoice = "tax_invoice";
    public const string BillOfSupply = "bill_of_supply";
    public const string Both = "invoice_cum_bill_of_supply";
    public const string Receipt = "receipt";

    /// <param name="rates">The GST rate of each item on it.</param>
    public static string For(string gstType, IReadOnlyCollection<decimal> rates) => gstType switch
    {
        GstTypes.Unregistered => Receipt,
        GstTypes.Composition => BillOfSupply,
        _ when rates.All(r => r > 0m) => TaxInvoice,
        _ when rates.All(r => r == 0m) => BillOfSupply,
        _ => Both,
    };
}

/// <summary>The GST of one rate on a bill: half CGST and half SGST in the brand's own state, or all IGST in another.</summary>
internal sealed record GstPart(decimal TaxRatePercent, decimal Taxable, decimal Cgst, decimal Sgst, decimal Igst = 0m)
{
    public decimal Tax => Cgst + Sgst + Igst;
}

/// <summary>The GST sums every bill uses, whether it's from a counter or for an online order.</summary>
internal static class GstSums
{
    /// <summary>
    /// The GST for each rate. CGST and SGST have to be the same, so each is worked out once and what's left is the
    /// taxable value. Together they always add up to what was charged.
    /// </summary>
    /// <param name="toOtherState">The parcel goes to another state than the brand's.</param>
    public static IReadOnlyList<GstPart> Of(IReadOnlyList<OrderItem> items, bool toOtherState = false) => items
        .GroupBy(i => i.Amounts.TaxRatePercent)
        .OrderBy(g => g.Key)
        .Select(g =>
        {
            var charged = g.Sum(i => i.Amounts.Total);
            if (toOtherState)
            {
                var all = OrderAmounts.Money(charged * g.Key / (100m + g.Key));
                return new GstPart(g.Key, charged - all, 0m, 0m, all);
            }

            var half = OrderAmounts.Money(charged * g.Key / 2m / (100m + g.Key));
            return new GstPart(g.Key, charged - half - half, half, half);
        })
        .ToList();

    /// <summary>
    /// The delivery charge of a brand that charges GST. It counts as part of the goods, so it has their rate, already
    /// inside it. When they have different rates it's shared between those by what the goods cost, so there's one
    /// amount for each rate, and together they're the charge.
    /// </summary>
    public static IReadOnlyList<OrderLineAmounts> Delivery(IReadOnlyList<OrderItem> items, decimal fee)
    {
        var rates = items.GroupBy(i => i.Amounts.TaxRatePercent).OrderBy(g => g.Key).ToList();
        // Free goods still go somewhere: then it's by their price, or by how many there are.
        Func<OrderItem, decimal> worth = items.Any(i => i.Amounts.Total > 0m) ? i => i.Amounts.Total
            : items.Any(i => i.Amounts.Gross > 0m) ? i => i.Amounts.Gross
            : i => i.Quantity;
        var all = items.Sum(worth);

        decimal soFar = 0m, given = 0m;
        var charge = OrderAmounts.Money(fee);
        var parts = new List<OrderLineAmounts>();
        foreach (var rate in rates)
        {
            // Each gets what the charge comes to up to it, less what the ones before it got.
            soFar += rate.Sum(worth);
            var share = OrderAmounts.Money(charge * soFar / all) - given;
            given += share;
            if (share > 0m)
            {
                parts.Add(OrderAmounts.DeliveryFee(share, rate.Key));
            }
        }

        return parts;
    }
}

/// <summary>A GST number and the state it belongs to.</summary>
internal static partial class Gstin
{
    /// <summary>Union territories without their own assembly, where the state's half is called UTGST.</summary>
    private static readonly string[] UnionTerritories = ["04", "26", "31", "35", "38"];

    public static bool IsValid(string? value) => value is not null && Pattern().IsMatch(value.Trim());

    /// <summary>The last one is worked out from the fourteen before it, so most slips of the hand show.</summary>
    public static bool HasRightLastLetter(string value)
    {
        const string Letters = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var sum = 0;
        for (var i = 0; i < 14; i++)
        {
            var part = Letters.IndexOf(value[i], StringComparison.Ordinal) * (i % 2 == 0 ? 1 : 2);
            sum += (part / 36) + (part % 36);
        }

        return value[14] == Letters[(36 - (sum % 36)) % 36];
    }

    public static string? StateCode(string? value) => IsValid(value) ? value!.Trim()[..2] : null;

    /// <summary>The state a brand sells from: its GST number's, or else the one its parcels leave from.</summary>
    public static string? HomeState(string? gstType, string? taxId, string? placeState, string? placePin) =>
        (gstType is GstTypes.Registered or GstTypes.Composition ? IndianStates.OfCode(StateCode(taxId)) : null)
        ?? IndianStates.Of(placeState, placePin);

    public static bool IsUnionTerritory(string? stateCode) => stateCode is not null && UnionTerritories.Contains(stateCode);

    [GeneratedRegex("^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$")]
    private static partial Regex Pattern();
}
