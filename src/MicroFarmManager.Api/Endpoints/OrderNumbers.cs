using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Order numbers from public.next_order_number, e.g. t261008-k4m: the channel letter (f farm,
/// t buyer app, s Shopify, w WooCommerce), the year, month and day in the farm's time zone, and
/// three random characters without vowels. Numbers already used by the farm are drawn again.
/// Responses send them upper-case (T261008-K4M).
/// </summary>
public static class OrderNumbers
{
    public const string Farm = "so";
    public const string Tatsoi = "ts";
    public const string Shopify = "shopify";
    public const string WooCommerce = "woo";
    public const string Shiso = "shiso";
    public const string Branded = "branded";

    public static Task<string> NextAsync(MicroFarmDbContext db, Guid organizationId, string prefix, CancellationToken cancellationToken) =>
        db.Database
            .SqlQuery<string>($"select public.next_order_number({organizationId}, {prefix}) as \"Value\"")
            .SingleAsync(cancellationToken);

    public static async Task<string> NextAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, string prefix, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, "select public.next_order_number(@organization_id, @prefix)");
        cmd.Parameters.AddWithValue("organization_id", organizationId);
        cmd.Parameters.AddWithValue("prefix", prefix);
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}
