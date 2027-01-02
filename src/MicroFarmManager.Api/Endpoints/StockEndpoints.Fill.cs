using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Filling packs from a loose item, such as ten 500 g packs from a sack of dal. Both counts move in one change, which
/// undo puts back. <c>private.fill_packs</c> keeps the rules.
/// </summary>
public static partial class StockEndpoints
{
    private const int MostPacks = 2000;

    private static void MapFill(RouteGroupBuilder group)
    {
        group.MapGet("/sizes/{productId:guid}/packs", PacksAsync).WithName("ListPacksToFill").RequirePermission("inventory:adjust");
        group.MapPost("/sizes/{productId:guid}/fill", FillAsync).WithName("FillPacks").RequirePermission("inventory:adjust").WithIdempotency();
    }

    /// <summary>
    /// The packs this loose item can fill. The one filled last is first, so the page starts with it. Then the ones that share
    /// a word with the loose item, because "Toor dal, loose" goes into "Toor dal, 500 g".
    /// </summary>
    private static async Task<IResult> PacksAsync(
        Guid productId, [FromServices] NpgsqlDataSource dataSource, [FromServices] ITenantContext tenant, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select loose.name, p.id, p.name, img.public_url, p.counts_stock, coalesce(n.in_hand, 0), p.holds, filled.at
            from public.products loose
            left join lateral (
                select q.*, private.pack_holds(q.net_amount, q.net_unit, q.pack_count, loose.loose_unit) as holds
                from public.products q
                join public.product_groups g on g.id = q.group_id and g.organization_id = q.organization_id
                where q.organization_id = loose.organization_id and q.is_active and q.loose_unit is null and g.removed_at is null
            ) p on p.holds is not null
            left join private.stock_numbers(@org_id) n on n.product_id = p.id
            left join lateral (
                select i.public_url from public.product_group_images i
                where i.group_id = p.group_id and i.organization_id = p.organization_id
                order by private.size_photo_rank(i.option_position, i.option_values, p.option1, p.option2, p.option3), i.sort_order
                limit 1
            ) img on true
            left join (
                select pack.product_id, max(c.created_at) as at
                from public.stock_changes c
                join public.packaged_stock pack on pack.stock_change_id = c.id and pack.organization_id = c.organization_id
                where c.organization_id = @org_id and c.kind = 'packed' and c.undone_at is null and exists (
                    select 1 from public.packaged_stock_transactions t join public.packaged_stock k on k.id = t.packaged_stock_id
                    where t.stock_change_id = c.id and t.organization_id = c.organization_id and k.product_id = @id)
                group by pack.product_id
            ) filled on filled.product_id = p.id
            where loose.id = @id and loose.organization_id = @org_id
            order by filled.at desc nulls last, lower(p.name), p.id
            limit {MostPacks}
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value).AddTyped("id", NpgsqlDbType.Uuid, productId);

        string? loose = null;
        var items = new List<StockPack>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            loose = reader.GetString(0);
            if (!reader.IsDBNull(1))
            {
                items.Add(new StockPack(
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.GetBoolean(4),
                    reader.GetInt32(5),
                    reader.GetDecimal(6),
                    reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7)));
            }
        }

        if (loose is null)
        {
            return NoSuchSize();
        }

        var words = NameWords(loose).ToHashSet(StringComparer.Ordinal);
        return Results.Ok(new StockPacksResponse([.. items
            .OrderByDescending(p => p.LastFilledAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(p => NameWords(p.Name).Distinct().Count(words.Contains))]));
    }

    private static async Task<IResult> FillAsync(
        Guid productId,
        [FromBody] FillPacksRequest request,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IRealtimeEventService realtime,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var errors = new Dictionary<string, string[]>();
        if (request.PackId == Guid.Empty)
        {
            errors["packId"] = ["Pick the pack."];
        }

        if (request.Packs is < 1 or > MaxUnits)
        {
            errors["packs"] = ["Type how many packs, from 1 to 1,000,000."];
        }

        if (request.BestBy < await TodayAsync(dataSource, orgId, cancellationToken))
        {
            errors["bestBy"] = ["This date has passed, so it couldn't be sold."];
        }

        if (!await SizeExistsAsync(dataSource, orgId, productId, cancellationToken))
        {
            return NoSuchSize();
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var result = await SaveAsync(dataSource, user, async (connection, transaction) =>
        {
            await using var fill = EndpointHelpers.Sql(connection, transaction, $"""
                select private.fill_packs(@org_id, {PlaceSql}, @id, @pack_id, @packs, @best_by)
                """);
            fill.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("id", NpgsqlDbType.Uuid, productId)
                .AddTyped("pack_id", NpgsqlDbType.Uuid, request.PackId)
                .AddTyped("packs", NpgsqlDbType.Integer, request.Packs)
                .AddTyped("best_by", NpgsqlDbType.Date, request.BestBy);
            return Results.Ok(new StockChangeResponse((Guid)(await fill.ExecuteScalarAsync(cancellationToken))!, request.Packs, 2));
        }, cancellationToken);
        return Published(result, realtime, orgId, [productId, request.PackId]);
    }

    /// <summary>The words of a name without its numbers and short ones, so "500 g" doesn't match "500 g".</summary>
    private static IEnumerable<string> NameWords(string name) =>
        NotLetters().Split(name.ToLowerInvariant()).Where(w => w.Length > 2);

    [GeneratedRegex(@"[^\p{L}\p{M}]+")]
    private static partial Regex NotLetters();
}

/// <param name="Name">The product and its size, e.g. "Toor dal, 500 g".</param>
/// <param name="CountsStock">When false InHand is 0 and means nothing: say "Not counted", never 0.</param>
/// <param name="Holds">How many grams or millilitres of the loose item one takes. What a whole fill takes is rounded up.</param>
/// <param name="LastFilledAt">When it was last filled from this loose item. Null when it never was.</param>
public sealed record StockPack(
    Guid ProductId, string Name, string? ImageUrl, bool CountsStock, int InHand, decimal Holds, DateTimeOffset? LastFilledAt);

public sealed record StockPacksResponse(IReadOnlyList<StockPack> Items);

/// <param name="BestBy">The expiry date on the new packs. Null when they have none.</param>
public sealed record FillPacksRequest(Guid PackId, int Packs, DateOnly? BestBy = null);
