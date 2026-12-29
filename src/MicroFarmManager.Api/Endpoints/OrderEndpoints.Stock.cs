using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Orders and the sizes a brand counts. The database keeps, sends and takes back stock by itself when an
/// order is saved or changes status; this only says what an order is short of.
/// </summary>
public static partial class OrderEndpoints
{
    internal sealed record ShortItem(Guid ProductId, string Name, int Units);

    /// <summary>An open order that staff still have to pack, so it holds stock or waits for it.</summary>
    internal static bool WaitsForStock(SalesOrderStatus status) =>
        status is SalesOrderStatus.Confirmed or SalesOrderStatus.InPreparation or SalesOrderStatus.Packed;

    private static Task<List<Guid>> CountedProductsAsync(MicroFarmDbContext db, Guid orderId, CancellationToken cancellationToken) =>
        db.Products
            .Where(p => p.CountsStock && db.SalesOrderLines.Any(l => l.SalesOrderId == orderId && l.ProductId == p.Id))
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);

    /// <summary>What an order still needs of the sizes the brand counts.</summary>
    internal static async Task<List<ShortItem>> ShortItemsAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid orderId, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            select l.product_id, min(l.product_name), sum(l.quantity_ordered - l.quantity_allocated)::int
            from public.sales_order_lines l
            join public.products p on p.id = l.product_id and p.organization_id = l.organization_id
            where l.sales_order_id = @id and l.organization_id = @org_id and p.counts_stock
              and l.quantity_allocated < l.quantity_ordered
            group by l.product_id
            order by 2
            """);
        command.Parameters.AddTyped("id", NpgsqlDbType.Uuid, orderId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        var items = new List<ShortItem>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            items.Add(new ShortItem(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetInt32(2)));
        }

        return items;
    }

    private static IResult NotEnoughStock(IReadOnlyList<ShortItem> items) => Results.Problem(
        title: "Not enough stock",
        detail: $"This order is short of {string.Join(" and ", items.Select(i => $"{i.Units} {i.Name}"))}. Add stock first, or pack it anyway if you have it in your hand.",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?>
        {
            ["code"] = "short_of_stock",
            ["items"] = items.Select(i => new { productId = i.ProductId, name = i.Name, units = i.Units }).ToList(),
        });

    /// <summary>Puts what the order is short of on the count, with this person's name in the history.</summary>
    private static Task<IResult> PackAnywayAsync(
        NpgsqlDataSource dataSource, Guid orgId, Guid userId, Guid orderId, CancellationToken cancellationToken) =>
        EndpointHelpers.CallFunctionAsync(
            dataSource,
            userId,
            "select private.pack_order_anyway(@org_id, @id)",
            p => p.AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("id", NpgsqlDbType.Uuid, orderId),
            _ => Results.Ok(),
            cancellationToken);
}
