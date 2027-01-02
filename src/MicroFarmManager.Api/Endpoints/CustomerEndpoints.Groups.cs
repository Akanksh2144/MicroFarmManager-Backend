using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Finding the right customers: what the list can be narrowed by, the groups a brand saves from that, and the tags its
/// team puts on people by hand. A saved group keeps the filters and not the people, so it's always up to date.
/// </summary>
public static partial class CustomerEndpoints
{
    private const int MaxTagName = 40;
    private const int MaxGroupName = 60;
    private const int MaxGroups = 100;
    private const int MaxFilterIds = 100;
    private const int MaxFilterDays = 3650;
    private const int MaxFilterPlace = 200;
    private const int MaxTagChanges = 100;
    private const int MaxTagged = 1000;
    private const decimal MaxFilterMoney = 999_999_999m;
    private const int MaxFilterOrders = 999_999;

    private static readonly string[] OfferChoices = ["yes", "no", "not_asked"];

    /// <summary>Groups that say something about orders, which not everyone may see.</summary>
    private static readonly string[] OrderGroups = ["new", "repeat", "not_back", "owes", "never", "top"];

    private static readonly JsonSerializerOptions FilterJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The orders that count, aliased <c>so</c>: not the deliveries of a subscription, which were paid for together, nor
    /// what came from a route spreadsheet, and only from places this person works at.
    /// </summary>
    private const string CountedOrdersSql = """
        so.organization_id = @org_id and @sees_orders
          and so.subscription_delivery_purchase_id is null
          and so.channel <> 'spreadsheet'
          and (@facility_ids::uuid[] is null or so.facility_id = any(@facility_ids))
        """;

    /// <summary>The tags of the customer <paramref name="customerId"/> names, as <c>ids</c> and <c>names</c> in the same order.</summary>
    private static string TagsSql(string customerId) => $"""
        select array_agg(t.id order by lower(t.name), t.id) as ids, array_agg(t.name order by lower(t.name), t.id) as names
        from public.customer_tag_links l
        join public.customer_tags t on t.id = l.tag_id and t.organization_id = l.organization_id and t.removed_at is null
        where l.customer_id = {customerId} and l.organization_id = @org_id
        """;

    private static void MapGroupRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/groups", ListGroupsAsync).WithName("ListGroupsOfCustomers").RequirePermission(ViewCustomers);
        group.MapPost("/groups", SaveGroupAsync).WithName("SaveGroupOfCustomers").RequirePermission("customers:manage");
        group.MapPatch("/groups/{savedGroupId:guid}", ChangeGroupAsync).WithName("ChangeGroupOfCustomers").RequirePermission("customers:manage");
        group.MapPost("/tags/changes", ChangeTagsAsync).WithName("ChangeCustomerTags").RequirePermission("customers:manage");
        group.MapPatch("/tags/{tagId:guid}", ChangeTagAsync).WithName("ChangeCustomerTag").RequirePermission("customers:manage");
    }

    /// <summary>
    /// The groups, the brand's own and its tags, each with how many customers are in it now. Someone who can't see orders
    /// doesn't get the groups that say something about orders.
    /// </summary>
    private static async Task<IResult> ListGroupsAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        var seesOrders = await permissions.HasPermissionAsync("orders:view", cancellationToken);
        var saved = new List<(Guid Id, string Name, CustomerFilters Filters)>();
        var tags = new List<CustomerTagCount>();
        await using (var command = dataSource.CreateCommand("""
            select g.id, g.name, g.filters::text from public.customer_segments g
            where g.organization_id = @org_id and g.removed_at is null
            order by lower(g.name), g.id;

            select t.id, t.name, count(*) filter (where c.is_active)::int
            from public.customer_tags t
            join public.customer_tag_links l on l.tag_id = t.id and l.organization_id = t.organization_id
            join public.customers c on c.id = l.customer_id and c.organization_id = l.organization_id
            where t.organization_id = @org_id and t.removed_at is null
            group by t.id
            order by lower(t.name), t.id
            """))
        {
            command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var kept = JsonSerializer.Deserialize<CustomerFilters>(reader.GetString(2), FilterJson) ?? new CustomerFilters();
                if (CheckFilter(kept, out var filters) is null && (seesOrders || !UsesOrders(filters)))
                {
                    saved.Add((reader.GetGuid(0), reader.GetString(1), filters));
                }
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                tags.Add(new CustomerTagCount(reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
            }
        }

        string[] ready = [.. CustomerGroups.Keys.Where(key => seesOrders || !OrderGroups.Contains(key))];
        await using var count = dataSource.CreateCommand();
        await BindPeopleAsync(count.Parameters, http, orgId, seesOrders, null, cancellationToken);
        var counts = ready.Select(key => CustomerGroups[key])
            .Concat(saved.Select((group, at) => Narrow(group.Filters, count.Parameters, $"_{at}")))
            .Select(where => $"count(*) filter (where {where})::int");
        count.CommandText = $"with {PeopleSql} select {string.Join(",\n", counts)} from people p";
        await using var numbers = await count.ExecuteReaderAsync(cancellationToken);
        await numbers.ReadAsync(cancellationToken);
        return Results.Ok(new CustomerGroupsResponse(
            ready.Select((key, at) => (key, at)).ToDictionary(r => r.key, r => numbers.GetInt32(r.at)),
            [.. saved.Select((group, at) => new SavedCustomerGroup(group.Id, group.Name, ToKeep(group.Filters), numbers.GetInt32(ready.Length + at)))],
            tags));
    }

    private static Task<IResult> SaveGroupAsync(
        [FromBody] SaveCustomerGroupRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        if (CheckName(request.Name, MaxGroupName, out var name) is { } noName)
        {
            return Task.FromResult(noName);
        }

        if (CheckGroup(request.Filters ?? new CustomerFilters(), out var filters) is { } invalid)
        {
            return Task.FromResult(invalid);
        }

        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await using var save = EndpointHelpers.Sql(connection, transaction, $"""
                with had as (
                    select count(*) as groups from public.customer_segments g where g.organization_id = @org_id and g.removed_at is null
                ),
                added as (
                    insert into public.customer_segments (organization_id, name, filters, created_by)
                    select @org_id, @name, @filters, auth.uid() from had where had.groups < {MaxGroups}
                    on conflict (organization_id, lower(name)) where removed_at is null do nothing
                    returning id
                )
                select (select groups from had) >= {MaxGroups}, (select id from added)
                """);
            save.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("name", NpgsqlDbType.Text, name)
                .AddTyped("filters", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(filters, FilterJson));
            await using var reader = await save.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            return reader.GetBoolean(0) ? EndpointHelpers.InUse($"You have {MaxGroups} groups, which is the most. Delete one you don't use first.")
                : reader.IsDBNull(1) ? NameTaken("group", name)
                : Results.Created($"/api/v1/customers/groups/{reader.GetGuid(1)}", new CustomerGroupName(reader.GetGuid(1), name));
        }, cancellationToken);
    }

    /// <summary>Gives a saved group another name or other filters, deletes it, or brings it back. What's left out stays.</summary>
    private static async Task<IResult> ChangeGroupAsync(
        Guid savedGroupId,
        [FromBody] ChangeCustomerGroupRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        string? name = null;
        if (request.Name is not null && CheckName(request.Name, MaxGroupName, out name) is { } noName)
        {
            return noName;
        }

        CustomerFilters? filters = null;
        if (request.Filters is not null && CheckGroup(request.Filters, out filters) is { } invalid)
        {
            return invalid;
        }

        await using var command = dataSource.CreateCommand("""
            update public.customer_segments
            set name = coalesce(@name, name), filters = coalesce(@filters, filters),
                removed_at = case when @removed is null then removed_at when @removed then coalesce(removed_at, now()) end
            where id = @id and organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("id", NpgsqlDbType.Uuid, savedGroupId)
            .AddTyped("name", NpgsqlDbType.Text, name)
            .AddTyped("filters", NpgsqlDbType.Jsonb, filters is null ? null : JsonSerializer.Serialize(filters, FilterJson))
            .AddTyped("removed", NpgsqlDbType.Boolean, request.Removed);
        return await SaveNamedAsync(command, "group", name, cancellationToken);
    }

    /// <summary>
    /// Puts tags on customers or takes them off, all of it or none. A tag that's only a name is made when the brand doesn't
    /// have it. Answers what to send to put everything back: only who really got or lost a tag.
    /// </summary>
    private static Task<IResult> ChangeTagsAsync(
        [FromBody] ChangeCustomerTagsRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var changes = request.Changes ?? [];
        if (changes.Count is 0 or > MaxTagChanges)
        {
            return Task.FromResult(EndpointHelpers.Invalid(
                nameof(request.Changes), changes.Count == 0 ? "Choose a tag first." : $"Change up to {MaxTagChanges} tags at a time."));
        }

        var names = new string?[changes.Count];
        for (var at = 0; at < changes.Count; at++)
        {
            var change = changes[at];
            if (change.CustomerIds is not { Count: > 0 and <= MaxTagged })
            {
                return Task.FromResult(EndpointHelpers.Invalid(
                    nameof(change.CustomerIds), change.CustomerIds is { Count: > 0 } ? $"Tag up to {MaxTagged:N0} customers at a time." : "Tick at least one customer."));
            }

            if (change.TagId is null && CheckName(change.Name, MaxTagName, out names[at]) is { } noName)
            {
                return Task.FromResult(noName);
            }
        }

        var orgId = tenant.FarmId.Value;
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            var undo = new List<CustomerTagChange>();
            for (var at = 0; at < changes.Count; at++)
            {
                await using var find = EndpointHelpers.Sql(connection, transaction, changes[at].TagId is not null
                    ? "select id from public.customer_tags where id = @id and organization_id = @org_id and removed_at is null for key share"
                    : """
                        insert into public.customer_tags (organization_id, name, created_by) values (@org_id, @name, auth.uid())
                        on conflict (organization_id, lower(name)) where removed_at is null do update set name = customer_tags.name
                        returning id
                        """);
                find.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("id", NpgsqlDbType.Uuid, changes[at].TagId)
                    .AddTyped("name", NpgsqlDbType.Text, names[at]);
                if (await find.ExecuteScalarAsync(cancellationToken) is not Guid tagId)
                {
                    return EndpointHelpers.NotFound("No tag with that id.");
                }

                await using var change = EndpointHelpers.Sql(connection, transaction, changes[at].Add
                    ? """
                        insert into public.customer_tag_links (organization_id, customer_id, tag_id, added_by)
                        select c.organization_id, c.id, @tag_id, auth.uid()
                        from public.customers c
                        where c.organization_id = @org_id and c.id = any(@customer_ids)
                          and c.account_number is distinct from @holder and c.account_number is distinct from @walk_in
                        order by c.id
                        on conflict do nothing
                        returning customer_id
                        """
                    : """
                        delete from public.customer_tag_links
                        where organization_id = @org_id and tag_id = @tag_id and customer_id = any(@customer_ids)
                        returning customer_id
                        """);
                change.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                    .AddTyped("tag_id", NpgsqlDbType.Uuid, tagId)
                    .AddTyped("customer_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, changes[at].CustomerIds!.Distinct().ToArray())
                    .AddTyped("holder", NpgsqlDbType.Text, DeliveryImport.RouteHolderAccount)
                    .AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount);
                var changed = new List<Guid>();
                await using var reader = await change.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    changed.Add(reader.GetGuid(0));
                }

                if (changed.Count > 0)
                {
                    undo.Add(new CustomerTagChange(tagId, null, changed, !changes[at].Add));
                }
            }

            undo.Reverse();
            return Results.Ok(new CustomerTagsChanged(undo.SelectMany(c => c.CustomerIds!).Distinct().Count(), undo));
        }, cancellationToken);
    }

    /// <summary>Gives a tag another name, takes it off everyone, or brings it back to who had it.</summary>
    private static async Task<IResult> ChangeTagAsync(
        Guid tagId,
        [FromBody] ChangeCustomerTagRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        string? name = null;
        if (request.Name is not null && CheckName(request.Name, MaxTagName, out name) is { } noName)
        {
            return noName;
        }

        if (request.Removed == true)
        {
            await using var uses = dataSource.CreateCommand("""
                select g.name from public.customer_segments g
                where g.organization_id = @org_id and g.removed_at is null and g.filters -> 'tagIds' ? @id
                order by lower(g.name) limit 1
                """);
            uses.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value).AddTyped("id", NpgsqlDbType.Text, tagId.ToString());
            if (await uses.ExecuteScalarAsync(cancellationToken) is string used)
            {
                return EndpointHelpers.InUse($"Your group \"{used}\" uses this tag. Change or delete that group first.");
            }
        }

        await using var command = dataSource.CreateCommand("""
            update public.customer_tags
            set name = coalesce(@name, name),
                removed_at = case when @removed is null then removed_at when @removed then coalesce(removed_at, now()) end
            where id = @id and organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("id", NpgsqlDbType.Uuid, tagId)
            .AddTyped("name", NpgsqlDbType.Text, name)
            .AddTyped("removed", NpgsqlDbType.Boolean, request.Removed);
        return await SaveNamedAsync(command, "tag", name, cancellationToken);
    }

    private static async Task<IResult> SaveNamedAsync(NpgsqlCommand command, string what, string? name, CancellationToken cancellationToken)
    {
        try
        {
            return await command.ExecuteNonQueryAsync(cancellationToken) == 0
                ? EndpointHelpers.NotFound($"No {what} with that id.")
                : Results.NoContent();
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return NameTaken(what, name);
        }
    }

    private static IResult NameTaken(string what, string? name) => Results.Problem(
        title: "Name already used",
        detail: name is null ? $"You have another {what} with that name now." : $"You already have a {what} called \"{name}\".",
        statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "name_taken" });

    private static IResult? CheckName(string? typed, int longest, out string name)
    {
        name = Regex.Replace(typed ?? string.Empty, @"\s+", " ").Trim();
        return name.Length is 0 ? EndpointHelpers.Invalid("name", "Give it a name.")
            : name.Length > longest ? EndpointHelpers.Invalid("name", $"Keep the name to {longest} characters.")
            : null;
    }

    /// <summary>A group is a set of filters, so it needs one. People in the archive are off the list, so they're in none.</summary>
    private static IResult? CheckGroup(CustomerFilters typed, out CustomerFilters filters)
    {
        if (CheckFilter(typed, out filters) is { } invalid)
        {
            return invalid;
        }

        if (filters.Group == "archived")
        {
            return EndpointHelpers.Invalid("group", "Archived customers can't be in a group. Bring them back first.");
        }

        filters = ToKeep(filters);
        return filters == new CustomerFilters() ? EndpointHelpers.Invalid("filters", "Choose at least one filter first.") : null;
    }

    private static CustomerFilters ToKeep(CustomerFilters filters) => filters.Group == "all" ? filters with { Group = null } : filters;

    private static bool UsesOrders(CustomerFilters filter) =>
        OrderGroups.Contains(filter.Group)
        || filter.Source is not null || filter.ProductIds is not null
        || (filter.SpentFrom ?? filter.SpentTo) is not null
        || (filter.OrdersFrom ?? filter.OrdersTo ?? filter.OrderedWithin ?? filter.NotOrderedFor) is not null;

    /// <summary>Tidies what was asked for. <paramref name="filter"/> then has a key of <see cref="CustomerGroups"/>, and null for what's empty.</summary>
    private static IResult? CheckFilter(CustomerFilters typed, out CustomerFilters filter)
    {
        var place = string.Join(", ", (typed.Place ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        filter = typed with
        {
            Q = EndpointHelpers.TrimOrNull(typed.Q),
            Group = EndpointHelpers.TrimOrNull(typed.Group)?.ToLowerInvariant() ?? "all",
            Source = EndpointHelpers.TrimOrNull(typed.Source)?.ToLowerInvariant(),
            Offers = EndpointHelpers.TrimOrNull(typed.Offers)?.ToLowerInvariant(),
            Place = place.Length == 0 ? null : place,
            ProductIds = typed.ProductIds is { Length: > 0 } ? [.. typed.ProductIds.Distinct()] : null,
            TagIds = typed.TagIds is { Length: > 0 } ? [.. typed.TagIds.Distinct()] : null,
        };
        if (!CustomerGroups.ContainsKey(filter.Group))
        {
            return EndpointHelpers.Invalid("group", $"Choose one of: {string.Join(", ", CustomerGroups.Keys)}.");
        }

        if (filter.Source is not null && !OrderSources.All.Contains(filter.Source))
        {
            return EndpointHelpers.Invalid("source", $"Choose one of: {string.Join(", ", OrderSources.All)}.");
        }

        if (filter.Offers is not null && !OfferChoices.Contains(filter.Offers))
        {
            return EndpointHelpers.Invalid("offers", $"Choose one of: {string.Join(", ", OfferChoices)}.");
        }

        if (filter.Q is { Length: > MaxCustomerSearch })
        {
            return EndpointHelpers.Invalid("q", $"Keep the search to {MaxCustomerSearch} characters.");
        }

        if (filter.Place is { Length: > MaxFilterPlace })
        {
            return EndpointHelpers.Invalid("place", $"Keep the cities and PIN codes to {MaxFilterPlace} characters.");
        }

        if (filter.ProductIds is { Length: > MaxFilterIds } || filter.TagIds is { Length: > MaxFilterIds })
        {
            return EndpointHelpers.Invalid(filter.TagIds is { Length: > MaxFilterIds } ? "tagIds" : "productIds", $"Choose up to {MaxFilterIds}.");
        }

        if (filter.SpentFrom is < 0 or > MaxFilterMoney || filter.SpentTo is < 0 or > MaxFilterMoney)
        {
            return EndpointHelpers.Invalid("spentFrom", "Use an amount of 0 or more.");
        }

        if (filter.OrdersFrom is < 0 or > MaxFilterOrders || filter.OrdersTo is < 0 or > MaxFilterOrders)
        {
            return EndpointHelpers.Invalid("ordersFrom", "Use a number of orders of 0 or more.");
        }

        return filter.OrderedWithin is < 1 or > MaxFilterDays || filter.NotOrderedFor is < 1 or > MaxFilterDays
            ? EndpointHelpers.Invalid("orderedWithin", $"Use between 1 and {MaxFilterDays} days.")
            : null;
    }

    /// <summary>
    /// The condition for a row <c>p</c> of <c>people</c>, for a filter that was checked, with what it needs added to
    /// <paramref name="parameters"/>. <paramref name="at"/> keeps the names of several filters in one command apart.
    /// Whatever is about orders holds for nobody when this person can't see orders.
    /// </summary>
    private static string Narrow(CustomerFilters filter, NpgsqlParameterCollection parameters, string at = "")
    {
        var all = new List<string> { $"({CustomerGroups[filter.Group!]})" };
        string Bind(string name, NpgsqlDbType type, object value)
        {
            parameters.AddTyped(name + at, type, value);
            return $"@{name}{at}";
        }

        void AboutOrders(string name, NpgsqlDbType type, object? value, Func<string, string> condition)
        {
            if (value is not null)
            {
                all.Add($"(@sees_orders and {condition(Bind(name, type, value))})");
            }
        }

        if (filter.Q is not null)
        {
            var search = OrderEndpoints.OrderSearch.From(filter.Q);
            parameters.AddTyped("search" + at, NpgsqlDbType.Text, search.Term).AddTyped("phone" + at, NpgsqlDbType.Text, search.Phone);
            all.Add(SearchSql(at));
        }

        AboutOrders("source", NpgsqlDbType.Text, filter.Source, v => $"p.source = {v}");
        AboutOrders("spent_from", NpgsqlDbType.Numeric, filter.SpentFrom, v => $"p.spent >= {v}");
        AboutOrders("spent_to", NpgsqlDbType.Numeric, filter.SpentTo, v => $"p.spent <= {v}");
        AboutOrders("orders_from", NpgsqlDbType.Integer, filter.OrdersFrom, v => $"p.orders >= {v}");
        AboutOrders("orders_to", NpgsqlDbType.Integer, filter.OrdersTo, v => $"p.orders <= {v}");
        AboutOrders("ordered_within", NpgsqlDbType.Integer, filter.OrderedWithin, v => $"p.last_on >= p.today - {v}");
        AboutOrders("not_ordered_for", NpgsqlDbType.Integer, filter.NotOrderedFor, v => $"p.last_on < p.today - {v}");
        AboutOrders("product_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, filter.ProductIds, v => $"""
            p.id in (
                select so.customer_id
                from public.sales_orders so
                join public.sales_order_lines l on l.sales_order_id = so.id and l.organization_id = so.organization_id
                join public.products i on i.id = l.product_id and i.organization_id = l.organization_id
                where {CountedOrdersSql} and so.status <> 'cancelled' and i.group_id = any({v})
                  and (@only::uuid[] is null or so.customer_id = any(@only)))
            """);

        if (filter.Place is not null)
        {
            var places = filter.Place.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(place => (Place: place, Code: place.Replace(" ", string.Empty)))
                .ToLookup(place => place.Code.All(char.IsAsciiDigit));
            var codes = Bind("codes", NpgsqlDbType.Array | NpgsqlDbType.Text, places[true].Select(place => $"{place.Code}%").ToArray());
            var cities = Bind("cities", NpgsqlDbType.Array | NpgsqlDbType.Text, places[false].Select(place => EndpointHelpers.ContainsPattern(place.Place)!).ToArray());
            all.Add($"(p.delivery_city ilike any({cities}) or replace(p.delivery_postal_code, ' ', '') like any({codes}))");
        }

        if (filter.TagIds is not null)
        {
            all.Add($"""
                p.id in (
                    select l.customer_id
                    from public.customer_tag_links l
                    join public.customer_tags t on t.id = l.tag_id and t.organization_id = l.organization_id and t.removed_at is null
                    where l.organization_id = @org_id and l.tag_id = any({Bind("tag_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, filter.TagIds)}))
                """);
        }

        if (filter.Offers is not null)
        {
            all.Add(filter.Offers switch
            {
                "yes" => "p.id in (select o.customer_id from offered o where o.agreed)",
                "no" => "p.id in (select o.customer_id from offered o where not o.agreed)",
                _ => "p.id not in (select o.customer_id from offered o)",
            });
        }

        return string.Join("\n  and ", all);
    }

    private static IReadOnlyList<CustomerTag> ReadTags(NpgsqlDataReader reader, int at) =>
        reader.IsDBNull(at) ? [] : [.. reader.GetFieldValue<Guid[]>(at).Zip(reader.GetFieldValue<string[]>(at + 1), (id, name) => new CustomerTag(id, name))];
}

/// <summary>
/// What customers can be narrowed by: the query of the list, what a download takes, and how a saved group is kept.
/// Someone has to match all of it, and one of several products, places or tags.
/// </summary>
public sealed record CustomerFilters
{
    /// <summary>A name, a business, an email or a phone number, however it's typed.</summary>
    public string? Q { get; init; }

    /// <summary>all, new, repeat, not_back, owes, never, top, agreed or archived.</summary>
    public string? Group { get; init; }

    /// <summary>Where they first came from.</summary>
    public string? Source { get; init; }

    public decimal? SpentFrom { get; init; }

    public decimal? SpentTo { get; init; }

    public int? OrdersFrom { get; init; }

    public int? OrdersTo { get; init; }

    /// <summary>Their last order was in this many days.</summary>
    public int? OrderedWithin { get; init; }

    /// <summary>Their last order was more than this many days ago. Someone who never ordered isn't in it.</summary>
    public int? NotOrderedFor { get; init; }

    /// <summary>Products they bought in any size.</summary>
    public Guid[]? ProductIds { get; init; }

    /// <summary>Cities, and PIN codes or how they start, with commas between them.</summary>
    public string? Place { get; init; }

    public Guid[]? TagIds { get; init; }

    /// <summary>Offers on WhatsApp: yes, no or not_asked.</summary>
    public string? Offers { get; init; }
}

public sealed record CustomerTag(Guid Id, string Name);

/// <param name="Customers">How many have it, without archived ones.</param>
public sealed record CustomerTagCount(Guid Id, string Name, int Customers);

public sealed record SavedCustomerGroup(Guid Id, string Name, CustomerFilters Filters, int Customers);

public sealed record CustomerGroupName(Guid Id, string Name);

/// <param name="Ready">How many are in each group that comes with the list, by its key.</param>
/// <param name="Saved">The brand's own, by name.</param>
public sealed record CustomerGroupsResponse(
    IReadOnlyDictionary<string, int> Ready, IReadOnlyList<SavedCustomerGroup> Saved, IReadOnlyList<CustomerTagCount> Tags);

public sealed record SaveCustomerGroupRequest(string? Name, CustomerFilters? Filters);

public sealed record ChangeCustomerGroupRequest(string? Name, CustomerFilters? Filters, bool? Removed);

/// <param name="TagId">A tag the brand has, or null for <paramref name="Name"/>.</param>
/// <param name="Add">True to put it on them, false to take it off.</param>
public sealed record CustomerTagChange(Guid? TagId, string? Name, IReadOnlyList<Guid>? CustomerIds, bool Add);

public sealed record ChangeCustomerTagsRequest(IReadOnlyList<CustomerTagChange>? Changes);

/// <param name="Customers">How many customers it made a difference to.</param>
/// <param name="Undo">What to send to put it back.</param>
public sealed record CustomerTagsChanged(int Customers, IReadOnlyList<CustomerTagChange> Undo);

public sealed record ChangeCustomerTagRequest(string? Name, bool? Removed);
