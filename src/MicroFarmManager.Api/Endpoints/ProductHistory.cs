using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Who changed a product and what was different. Read what products are once they're locked, and after the save add a
/// line for each one that isn't the same any more, in the same transaction. The panel says it in words.
/// </summary>
internal static class ProductHistory
{
    /// <summary>A new product, which was nothing before.</summary>
    public const string Nothing = "{}";

    /// <summary>What these products are now. Keep it until the save is done.</summary>
    public static async Task<string> ReadAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] groupIds, CancellationToken cancellationToken)
    {
        await using var read = EndpointHelpers.Sql(connection, transaction,
            "select coalesce(jsonb_object_agg(d.group_id, d.details), '{}')::text from private.product_details(@org_id, @ids) d");
        read.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groupIds);
        return (string)(await read.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <param name="before">From <see cref="ReadAsync"/>, or <see cref="Nothing"/>.</param>
    /// <param name="source">One of <see cref="ProductChangeSources"/>.</param>
    public static async Task AddAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, Guid[] groupIds, string before, string source, Guid? actorId,
        CancellationToken cancellationToken)
    {
        await using var add = EndpointHelpers.Sql(connection, transaction,
            "select private.add_product_changes(@org_id, @ids, @before, @source, @actor_id)");
        add.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, groupIds)
            .AddTyped("before", NpgsqlDbType.Jsonb, before)
            .AddTyped("source", NpgsqlDbType.Text, source)
            .AddTyped("actor_id", NpgsqlDbType.Uuid, actorId);
        await add.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Where a change was made, as <c>product_changes.source</c>.</summary>
internal static class ProductChangeSources
{
    public const string Form = "form";
    public const string Several = "several";
    public const string Undo = "undo";
    public const string Scan = "scan";
}

/// <param name="Day">The day it was, where the brand is.</param>
/// <param name="Source">form, several, undo, spreadsheet, shopify, scan or schedule.</param>
/// <param name="Changes">
/// fields has each one as [before, after], texts names the long ones, and sizes has each size that was added, removed or changed.
/// </param>
/// <param name="Name">Who did it. Null when nobody did.</param>
public sealed record ProductChange(
    long Id, DateTimeOffset At, DateOnly Day, string Source, bool IsNew, JsonObject Changes, bool IsYou, string? Name);

public static partial class ProductGroupEndpoints
{
    private const int ChangesShown = 200;

    private static async Task<IResult> HistoryAsync(
        Guid id,
        ClaimsPrincipal user,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var seesCosts = await permissions.HasAnyPermissionAsync(CostPermissions, cancellationToken);
        // A product from before this was kept has no lines yet, and that isn't the same as no product.
        await using var command = dataSource.CreateCommand("""
            select h.id, h.created_at, (h.created_at at time zone coalesce(nullif(btrim(o.timezone), ''), 'UTC'))::date,
                   h.source, h.is_new, h.changes::text, h.actor_user_id, h.actor_name
            from public.product_groups g
            join public.organizations o on o.id = g.organization_id
            left join public.product_changes h on h.group_id = g.id and h.organization_id = g.organization_id
            where g.id = @id and g.organization_id = @org_id and g.removed_at is null
            order by h.id desc
            limit @limit
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("limit", NpgsqlDbType.Integer, ChangesShown);
        var callerId = OrganizationAuthorization.CallerId(user);
        var isSaved = false;
        var changes = new List<ProductChange>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            isSaved = true;
            if (reader.IsDBNull(0))
            {
                break;
            }

            var isNew = reader.GetBoolean(4);
            var what = JsonNode.Parse(reader.GetString(5))!.AsObject();
            if (!seesCosts && !HideCosts(what) && !isNew)
            {
                continue;
            }

            changes.Add(new ProductChange(
                reader.GetInt64(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetFieldValue<DateOnly>(2),
                reader.GetString(3),
                isNew,
                what,
                !reader.IsDBNull(6) && reader.GetGuid(6) == callerId,
                Text(reader, 7)));
        }

        return isSaved ? Results.Ok(changes) : EndpointHelpers.NotFound("Product not found.");
    }

    /// <summary>Takes out what a size costs. False when nothing else is left to show.</summary>
    private static bool HideCosts(JsonObject changes)
    {
        if (changes["sizes"] is JsonArray sizes)
        {
            foreach (var size in sizes.OfType<JsonObject>().ToArray())
            {
                if (size["fields"] is JsonObject fields && fields.Remove("cost") && fields.Count == 0)
                {
                    sizes.Remove(size);
                }
            }

            if (sizes.Count == 0)
            {
                changes.Remove("sizes");
            }
        }

        return changes.Count > 0;
    }

    /// <summary>
    /// Every product these changes are about, locked before any of them is made. Products come first and in one order,
    /// as in a save, so two people changing the same ones take turns.
    /// </summary>
    private static async Task<Guid[]> LockChangedAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orgId, IReadOnlyList<ProductGroupChange> changes, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(connection, transaction, """
            select g.id
            from public.product_groups g
            where g.organization_id = @org_id and g.removed_at is null
              and (g.id = any(@ids)
                   or g.id in (select p.group_id from public.products p where p.organization_id = @org_id and p.id = any(@sizes) and p.is_active)
                   or g.id in (select i.group_id from public.product_group_images i where i.organization_id = @org_id and i.id = any(@photos)))
            order by g.id
            for update of g
            """);
        command.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, changes.SelectMany(c => (c.Ids ?? []).Concat((c.AddPhotos ?? []).Select(p => p.ProductId))).Distinct().ToArray())
            .AddTyped("photos", NpgsqlDbType.Array | NpgsqlDbType.Uuid, changes.SelectMany(c => c.RemovePhotos ?? []).Distinct().ToArray())
            .AddTyped("sizes", NpgsqlDbType.Array | NpgsqlDbType.Uuid, changes
                .SelectMany(c => (c.Offers ?? []).Select(o => o.Id).Concat((c.Prices ?? []).Select(p => p.Id)))
                .Distinct().ToArray());
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return [.. ids];
    }
}
