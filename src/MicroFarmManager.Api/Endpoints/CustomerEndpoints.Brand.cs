using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Customers for brands: the list with what each one bought and owes, the page for one customer, notes,
/// whether they want offers, and the download. Every number is added up from all their orders, by the
/// rules of the order list.
/// </summary>
public static partial class CustomerEndpoints
{
    private const int DefaultCustomerPage = 50;
    private const int MaxCustomerPage = 100;
    private const int MaxCustomerSearch = 100;
    private const int MaxCustomerEntries = 200;
    private const int MaxNoteLength = 2000;
    private const int MaxOwingOrders = 5;
    private const int MaxDownloadsShown = 5;
    private const int NewCustomerDays = 30;
    private const int NotBackDays = 60;

    internal static readonly string[] ViewCustomers = ["customers:view", "customers:manage"];

    /// <summary>The groups above the list. Fixed SQL for a row aliased <c>p</c>.</summary>
    private static readonly Dictionary<string, string> CustomerGroups = new(StringComparer.Ordinal)
    {
        ["all"] = "p.is_active",
        ["new"] = $"p.is_active and p.first_on >= p.today - {NewCustomerDays}",
        ["repeat"] = "p.is_active and p.orders >= 2",
        ["not_back"] = $"p.is_active and p.last_on < p.today - {NotBackDays}",
        ["owes"] = "p.is_active and p.owed > 0",
        // Someone a file says ordered before, in another shop, isn't new to the brand.
        ["never"] = """
            p.is_active and @sees_orders and p.orders = 0 and p.id not in (
                select h.customer_id from public.customer_history h
                where h.organization_id = @org_id and h.kind = 'past_orders' and h.past_orders > 0)
            """,
        // A tenth of the people who spent anything, and at least one.
        ["top"] = """
            p.is_active and p.id in (
                select t.id from people t where t.is_active and t.spent > 0
                order by t.spent desc, t.last_on desc nulls last, lower(t.name), t.id
                limit (select ceil(count(*) * 0.1)::int from people t where t.is_active and t.spent > 0))
            """,
        ["agreed"] = "p.is_active and p.id in (select o.customer_id from offered o where o.agreed)",
        ["archived"] = "not p.is_active",
    };

    private static readonly Dictionary<string, string> CustomerSorts = new(StringComparer.Ordinal)
    {
        ["last_order"] = "p.last_on desc nulls last, p.last_at desc nulls last, p.created_at desc, p.id",
        ["spent"] = "p.spent desc, p.last_on desc nulls last, lower(p.name), p.id",
        ["orders"] = "p.orders desc, p.last_on desc nulls last, lower(p.name), p.id",
        ["name"] = "lower(p.name), p.id",
        ["added"] = "p.created_at desc, p.id",
    };

    /// <summary>For a yes, how they agreed, or that nobody said how. For a no, staff can only say that they were told.</summary>
    private static readonly string[] AgreedHow = ["shop", "phone", "whatsapp", "form", HowUnsaid];

    private const string HowUnsaid = "unsaid";

    private static readonly string[] DownloadChoices = ["all", "shown", "picked"];

    private static readonly string[] DownloadFileTypes = ["xlsx", "csv"];

    /// <summary>
    /// What the brand got for an order aliased <c>so</c>, less what it gave back. A shop's order can be paid
    /// without us knowing the payment, so a paid one counts for what it's worth.
    /// </summary>
    private static readonly string KeptSql = $"""
        (case so.payment_status
             when 'paid' then so.total_amount - so.reduced_amount
             when 'partially_paid' then greatest({OrderPayments.PaidSql("so")} - so.refunded_amount, 0)
             else 0 end)
        """;

    /// <summary>
    /// Every customer of the brand as <c>people</c>, with their numbers, and what they said about offers as <c>offered</c>.
    /// Needs @org_id, @holder, @walk_in, @sees_orders, @facility_ids and @only. Someone who can't see orders gets no numbers.
    /// </summary>
    private static readonly string PeopleSql = $"""
        numbers as materialized (
            select so.customer_id,
                   count(*) filter (where so.status <> 'cancelled')::int as orders,
                   coalesce(sum({KeptSql}) filter (where so.status <> 'cancelled'), 0) as spent,
                   avg(so.total_amount - so.reduced_amount) filter (where so.status <> 'cancelled') as average_order,
                   coalesce(sum(case when so.status = 'delivered' and so.payment_status in ('pending', 'partially_paid')
                                     then {OrderPayments.DueSql("so")} end), 0) as owed,
                   min(so.order_date) filter (where so.status <> 'cancelled') as first_on,
                   max(so.order_date) filter (where so.status <> 'cancelled') as last_on,
                   max(so.created_at) filter (where so.status <> 'cancelled') as last_at,
                   (array_agg(so.channel order by so.created_at))[1] as first_channel
            from public.sales_orders so
            where {CountedOrdersSql}
              and (@only::uuid[] is null or so.customer_id = any(@only))
            group by so.customer_id
        ),
        people as materialized (
            select c.*, (select private.brand_today(@org_id)) as today,
                   coalesce(n.orders, 0) as orders, coalesce(n.spent, 0) as spent, coalesce(n.owed, 0) as owed,
                   n.average_order, n.first_on, n.last_on, n.last_at,
                   case when not @sees_orders then null
                        when c.created_from = 'shopify_file' then '{StorefrontProviders.Shopify}'
                        when n.first_channel is not null then n.first_channel
                        when c.created_from = 'app_signup' then
                            case when exists (
                                     select 1 from public.app_customer_farm_links l
                                     join public.app_customer_memberships m on m.user_id = l.user_id and m.organization_id = l.organization_id
                                     where l.customer_id = c.id and l.organization_id = c.organization_id and m.scope = 'shiso')
                                 then '{OrderSources.Shiso}' else '{OrderSources.App}' end
                        else '{OrderSources.Staff}' end as source
            from public.customers c
            left join numbers n on n.customer_id = c.id
            where c.organization_id = @org_id and c.joined_into is null
              and c.account_number is distinct from @holder and c.account_number is distinct from @walk_in
              and (@only::uuid[] is null or c.id = any(@only))
        ),
        offered as materialized (
            select o.customer_id, o.agreed from private.customer_offers(@org_id, @only) o
        )
        """;

    private static string SearchSql(string at) => $"""
        (p.name ilike @search{at} or p.company_name ilike @search{at} or p.contact_name ilike @search{at} or p.email ilike @search{at}
         or (@phone{at}::text is not null and regexp_replace(p.phone, '[^0-9]', '', 'g') like @phone{at}))
        """;

    private static void MapBrandRoutes(RouteGroupBuilder group)
    {
        group.MapGet("/list", ListForBrandAsync).WithName("ListCustomersForBrand").RequirePermission(ViewCustomers);
        group.MapGet("/{id:guid}/page", GetPageAsync).WithName("GetCustomerPage").RequirePermission(ViewCustomers);
        group.MapPost("/{id:guid}/notes", AddNoteAsync).WithName("AddCustomerNote").RequirePermission("customers:manage").WithIdempotency();
        group.MapPatch("/{id:guid}/notes/{noteId:guid}", RemoveNoteAsync).WithName("RemoveCustomerNote").RequirePermission("customers:manage");
        group.MapPut("/{id:guid}/offers", SaveOffersAsync).WithName("SaveCustomerOffers").RequirePermission("customers:manage");
        group.MapGet("/downloads", ListDownloadsAsync).WithName("ListCustomerDownloads").RequirePermission("customers:export");
        group.MapPost("/downloads", DownloadAsync).WithName("DownloadCustomers").RequirePermission("customers:export");
        MapGroupRoutes(group);
        MapJoinRoutes(group);
        MapOfferRoutes(group);
    }

    /// <summary>
    /// A page of customers who match <see cref="CustomerFilters"/>. <c>sort</c> is last_order, spent, orders, name or added.
    /// </summary>
    private static async Task<IResult> ListForBrandAsync(
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        [AsParameters] CustomerFilters filters,
        string? sort,
        int? offset,
        int? limit,
        CancellationToken cancellationToken)
    {
        if (CheckFilter(filters, out var filter) is { } invalid)
        {
            return invalid;
        }

        var sortKey = EndpointHelpers.TrimOrNull(sort)?.ToLowerInvariant() ?? "last_order";
        if (!CustomerSorts.TryGetValue(sortKey, out var order))
        {
            return EndpointHelpers.Invalid(nameof(sort), $"Choose one of: {string.Join(", ", CustomerSorts.Keys)}.");
        }

        if (limit is <= 0 or > MaxCustomerPage)
        {
            return EndpointHelpers.Invalid(nameof(limit), $"Limit must be between 1 and {MaxCustomerPage}.");
        }

        if (offset is < 0)
        {
            return EndpointHelpers.Invalid(nameof(offset), "Offset can't be negative.");
        }

        var seesOrders = await permissions.HasPermissionAsync("orders:view", cancellationToken);
        await using var command = dataSource.CreateCommand();
        await BindPeopleAsync(command.Parameters, http, tenant.FarmId.Value, seesOrders, null, cancellationToken);
        command.Parameters.AddTyped("offset", NpgsqlDbType.Integer, offset ?? 0)
            .AddTyped("limit", NpgsqlDbType.Integer, limit ?? DefaultCustomerPage)
            .AddTyped("named", NpgsqlDbType.Array | NpgsqlDbType.Uuid, filter.ProductIds ?? []);
        command.CommandText = $"""
            with {PeopleSql},
            matched as (
                select p.*, row_number() over (order by {order}) as place
                from people p
                where {Narrow(filter, command.Parameters)}
            )
            select n.*,
                   (select count(*) from matched)::int,
                   {(filter.Q is null ? "0" : $"(select count(*) from people p where not p.is_active and {SearchSql(string.Empty)})::int")},
                   r.*
            from (
                select count(*) filter (where {CustomerGroups["all"]})::int,
                       count(*) filter (where {CustomerGroups["new"]})::int,
                       count(*) filter (where {CustomerGroups["repeat"]})::int,
                       count(*) filter (where {CustomerGroups["not_back"]})::int,
                       count(*) filter (where {CustomerGroups["owes"]})::int,
                       count(*) filter (where {CustomerGroups["archived"]})::int
                from people p
            ) n
            left join lateral (
                select m.id, m.name, m.company_name, m.phone, m.email, m.delivery_city, m.delivery_country, m.source,
                       m.orders, m.spent, m.owed, btrim(m.currency), m.last_on, m.is_active, tags.ids, tags.names
                from matched m
                left join lateral ({TagsSql("m.id")}) tags on true
                where m.place > @offset and m.place <= @offset::bigint + @limit
                order by m.place
            ) r on true;

            select g.id, g.name from public.product_groups g
            where g.organization_id = @org_id and g.id = any(@named)
            order by lower(g.name), g.id
            """;

        var items = new List<CustomerListItem>();
        var counts = new CustomerListCounts(0, 0, 0, 0, 0, 0);
        var (total, archivedMatches) = (0, 0);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts = new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5));
            (total, archivedMatches) = (reader.GetInt32(6), reader.GetInt32(7));
            if (reader.IsDBNull(8))
            {
                break;
            }

            items.Add(new CustomerListItem(
                reader.GetGuid(8),
                reader.GetString(9),
                Text(reader, 10),
                Text(reader, 11),
                Text(reader, 12),
                Text(reader, 13),
                reader.GetString(14),
                Text(reader, 15),
                reader.GetInt32(16),
                reader.GetDecimal(17),
                reader.GetDecimal(18),
                reader.GetString(19),
                reader.IsDBNull(20) ? null : reader.GetFieldValue<DateOnly>(20),
                reader.GetBoolean(21),
                ReadTags(reader, 22)));
        }

        // Their names, because someone who can open Customers can't always open Products.
        var products = new List<CustomerFilterProduct>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            products.Add(new CustomerFilterProduct(reader.GetGuid(0), reader.GetString(1)));
        }

        return Results.Ok(new CustomerListResponse(items, total, archivedMatches, counts, seesOrders, products));
    }

    /// <summary>
    /// Everything the page for one customer shows besides their orders, which come from the order list. For someone who
    /// was joined into another record it answers with that one, so its id can differ from the one asked for.
    /// </summary>
    private static async Task<IResult> GetPageAsync(
        Guid id,
        HttpContext http,
        [FromServices] MicroFarmDbContext db,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        Task<CustomerRecord?> FindAsync(Guid wanted) => db.Customers.AsNoTracking()
            .FirstOrDefaultAsync(
                c => c.Id == wanted && (c.AccountNumber == null
                    || (c.AccountNumber != DeliveryImport.RouteHolderAccount && c.AccountNumber != PosCustomers.WalkInAccount)),
                cancellationToken);

        var customer = await FindAsync(id);
        if (customer is null
            && await db.Customers.IgnoreQueryFilters().Where(c => c.Id == id && c.OrganizationId == orgId)
                .Select(c => c.JoinedInto).FirstOrDefaultAsync(cancellationToken) is { } kept)
        {
            // An old link to someone who was joined opens the record that was kept.
            customer = await FindAsync(kept);
            id = kept;
        }

        if (customer is null)
        {
            return EndpointHelpers.NotFound("No customer with that id.");
        }

        var seesOrders = await permissions.HasPermissionAsync("orders:view", cancellationToken);
        await using var command = dataSource.CreateCommand($"""
            with {PeopleSql}
            select p.orders, p.spent, p.average_order, p.owed, p.first_on, p.last_on, p.source, g.name, g.standard_discount_percent,
                   exists (select 1 from public.app_customer_farm_links l where l.customer_id = p.id and l.organization_id = @org_id)
            from people p
            left join public.customer_groups g on g.id = p.group_id and g.organization_id = p.organization_id;

            select so.id, so.order_number, {OrderPayments.DueSql("so")}, btrim(so.currency)
            from public.sales_orders so
            where so.organization_id = @org_id and so.customer_id = any(@only) and @sees_orders
              and so.status = 'delivered' and so.payment_status in ('pending', 'partially_paid')
              and so.subscription_delivery_purchase_id is null and so.channel <> 'spreadsheet'
              and (@facility_ids::uuid[] is null or so.facility_id = any(@facility_ids))
            order by so.order_date, so.created_at
            limit {MaxOwingOrders};

            select l.name, l.address_line1, l.address_line2, l.city, l.state_province, l.postal_code
            from public.customer_locations l
            where l.customer_id = any(@only) and l.organization_id = @org_id and not l.is_primary and l.status = 'active'
              and nullif(btrim(l.address_line1), '') is not null
            order by lower(l.name), l.id;

            {OffersSql};

            {EntriesSql("null::uuid")};

            {TagsSql("any(@only)")};
            """);
        await BindPeopleAsync(command.Parameters, http, orgId, seesOrders, [id], cancellationToken);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var numbers = seesOrders
            ? new CustomerNumbers(
                reader.GetInt32(0),
                reader.GetDecimal(1),
                reader.IsDBNull(2) ? null : decimal.Round(reader.GetDecimal(2), 2),
                reader.GetDecimal(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateOnly>(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateOnly>(5))
            : null;
        var source = Text(reader, 6);
        var groupName = Text(reader, 7);
        // Their own discount wins, then their group's, as on an order.
        var discount = customer.StandardDiscountPercent > 0m ? customer.StandardDiscountPercent
            : reader.IsDBNull(8) ? 0m : reader.GetDecimal(8);
        var hasLogin = reader.GetBoolean(9);

        var owing = new List<CustomerOwingOrder>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            owing.Add(new CustomerOwingOrder(reader.GetGuid(0), reader.GetString(1), reader.GetDecimal(2), reader.GetString(3)));
        }

        var addresses = new List<CustomerOtherAddress>();
        await reader.NextResultAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            addresses.Add(new CustomerOtherAddress(
                reader.GetString(0), Text(reader, 1), Text(reader, 2), Text(reader, 3), Text(reader, 4), Text(reader, 5)));
        }

        await reader.NextResultAsync(cancellationToken);
        var offers = await ReadOffersAsync(reader, cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        var entries = await ReadEntriesAsync(reader, cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var tags = ReadTags(reader, 0);

        return Results.Ok(new CustomerPageResponse(
            CustomerResponse.From(customer), source, numbers, owing, addresses, discount, groupName, hasLogin, offers, entries, tags));
    }

    private static Task<IResult> AddNoteAsync(
        Guid id,
        [FromBody] AddCustomerNoteRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        var body = EndpointHelpers.TrimOrNull(request.Body);
        if (body is null or { Length: > MaxNoteLength })
        {
            return Task.FromResult(EndpointHelpers.Invalid(
                nameof(request.Body), body is null ? "Write something in the note." : $"Keep the note to {MaxNoteLength} characters."));
        }

        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            await using var insert = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_notes (organization_id, customer_id, body, created_by)
                select c.organization_id, c.id, @body, auth.uid()
                from public.customers c
                where c.id = @customer_id and c.organization_id = @org_id
                returning id, customer_id
                """);
            insert.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("customer_id", NpgsqlDbType.Uuid, id)
                .AddTyped("body", NpgsqlDbType.Text, body);
            Guid noteId;
            await using (var saved = await insert.ExecuteReaderAsync(cancellationToken))
            {
                if (!await saved.ReadAsync(cancellationToken))
                {
                    return EndpointHelpers.NotFound("No customer with that id.");
                }

                // A note for someone who was joined a moment ago goes to the record that was kept.
                (noteId, id) = (saved.GetGuid(0), saved.GetGuid(1));
            }

            await using var read = EndpointHelpers.Sql(connection, transaction, EntriesSql("@note_id"));
            read.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("only", NpgsqlDbType.Array | NpgsqlDbType.Uuid, new[] { id })
                .AddTyped("note_id", NpgsqlDbType.Uuid, noteId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            return Results.Created($"/api/v1/customers/{id}/page", (await ReadEntriesAsync(reader, cancellationToken)).Single());
        }, cancellationToken);
    }

    /// <summary>Takes a note off the page, or puts it back.</summary>
    private static async Task<IResult> RemoveNoteAsync(
        Guid id,
        Guid noteId,
        [FromBody] RemoveCustomerNoteRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            update public.customer_notes
            set removed_at = case when @removed then coalesce(removed_at, now()) end
            where id = @note_id and customer_id = @customer_id and organization_id = @org_id
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, id)
            .AddTyped("note_id", NpgsqlDbType.Uuid, noteId)
            .AddTyped("removed", NpgsqlDbType.Boolean, request.Removed);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 0
            ? EndpointHelpers.NotFound("No note with that id.")
            : Results.NoContent();
    }

    /// <summary>Saves what the customer told the team about offers on WhatsApp.</summary>
    private static Task<IResult> SaveOffersAsync(
        Guid id,
        [FromBody] SaveCustomerOffersRequest request,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        CancellationToken cancellationToken)
    {
        if (request.Agreed && request.How is not null && !AgreedHow.Contains(request.How))
        {
            return Task.FromResult(EndpointHelpers.Invalid(nameof(request.How), $"Say how they agreed, or leave it out: {string.Join(", ", AgreedHow)}."));
        }

        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            if (await SaveConsentAsync(connection, transaction, tenant.FarmId.Value, id, request.Agreed, request.How, cancellationToken) is { } refused)
            {
                return refused;
            }

            await using var read = EndpointHelpers.Sql(connection, transaction, OffersSql);
            read.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value)
                .AddTyped("only", NpgsqlDbType.Array | NpgsqlDbType.Uuid, new[] { id });
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            return Results.Ok(await ReadOffersAsync(reader, cancellationToken));
        }, cancellationToken);
    }

    /// <summary>Null when it was saved, otherwise why not.</summary>
    private static async Task<IResult?> SaveConsentAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid organizationId,
        Guid customerId,
        bool agreed,
        string? how,
        CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(
            connection, transaction, "select private.save_customer_consent(@org_id, @customer_id, @agreed, @how)");
        save.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, customerId)
            .AddTyped("agreed", NpgsqlDbType.Boolean, agreed)
            .AddTyped("how", NpgsqlDbType.Text, agreed ? how ?? HowUnsaid : "told_us");
        return await save.ExecuteScalarAsync(cancellationToken) switch
        {
            "saved" => null,
            "no_customer" => EndpointHelpers.NotFound("No customer with that id."),
            "no_phone" => EndpointHelpers.Invalid("Phone", "Add their phone number first. Offers go to it on WhatsApp."),
            _ => Results.Problem(
                title: "They sent STOP",
                detail: "This customer sent STOP on WhatsApp, so only they can turn offers on again. Ask them to send START to your WhatsApp number.",
                statusCode: StatusCodes.Status409Conflict,
                extensions: new Dictionary<string, object?> { ["code"] = "sent_stop" }),
        };
    }

    private static async Task<IResult> ListDownloadsAsync(
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select d.created_at, d.customers, d.which, d.file_type, {TeamNameSql}
            from public.customer_downloads d
            left join auth.users u on u.id = d.downloaded_by
            left join public.organization_memberships m on m.user_id = u.id and m.organization_id = d.organization_id
            where d.organization_id = @org_id
            order by d.created_at desc
            limit {MaxDownloadsShown}
            """);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        var items = new List<CustomerDownload>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new CustomerDownload(
                reader.GetFieldValue<DateTimeOffset>(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), Text(reader, 4)));
        }

        return Results.Ok(items);
    }

    /// <summary>
    /// The customers to put in a file, and a record of who took them. <c>which</c> is all, shown (what the search and
    /// filters found) or picked (<c>customerIds</c>). The panel makes the file.
    /// </summary>
    private static async Task<IResult> DownloadAsync(
        [FromBody] DownloadCustomersRequest request,
        HttpContext http,
        [FromServices] NpgsqlDataSource dataSource,
        [FromServices] ITenantContext tenant,
        [FromServices] ICallerContext caller,
        [FromServices] IPermissionChecker permissions,
        CancellationToken cancellationToken)
    {
        if (!DownloadChoices.Contains(request.Which))
        {
            return EndpointHelpers.Invalid(nameof(request.Which), $"Choose one of: {string.Join(", ", DownloadChoices)}.");
        }

        if (!DownloadFileTypes.Contains(request.FileType))
        {
            return EndpointHelpers.Invalid(nameof(request.FileType), $"Choose one of: {string.Join(", ", DownloadFileTypes)}.");
        }

        var picked = request.Which == "picked" ? request.CustomerIds?.Distinct().ToArray() ?? [] : null;
        if (picked is { Length: 0 })
        {
            return EndpointHelpers.Invalid(nameof(request.CustomerIds), "Tick at least one customer.");
        }

        var asked = request.Which == "shown"
            ? request.Filters ?? new CustomerFilters { Q = request.Q, Group = request.Group, Source = request.Source }
            : new CustomerFilters();
        if (CheckFilter(asked, out var filter) is { } invalid)
        {
            return invalid;
        }

        var orgId = tenant.FarmId.Value;
        var seesOrders = await permissions.HasPermissionAsync("orders:view", cancellationToken);
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (connection, transaction) =>
        {
            var items = new List<CustomerFileRow>();
            await using (var command = EndpointHelpers.Sql(connection, transaction, string.Empty))
            {
                await BindPeopleAsync(command.Parameters, http, orgId, seesOrders, picked, cancellationToken);
                command.CommandText = $"""
                with {PeopleSql}
                select p.name, p.company_name, p.phone, p.email, p.delivery_address_line1, p.delivery_address_line2, p.delivery_city,
                       p.delivery_state_province, p.delivery_postal_code, p.delivery_country, p.source, p.orders, p.spent, p.owed,
                       btrim(p.currency), p.first_on, p.last_on, o.agreed, p.standard_discount_percent, p.tax_identifier,
                       p.created_at, p.is_active, tags.names
                from people p
                left join offered o on o.customer_id = p.id
                left join lateral ({TagsSql("p.id")}) tags on true
                where {(picked is null ? Narrow(filter, command.Parameters) : "true")}
                order by lower(p.name), p.id
                """;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    items.Add(new CustomerFileRow(
                        reader.GetString(0), Text(reader, 1), Text(reader, 2), Text(reader, 3), Text(reader, 4), Text(reader, 5),
                        Text(reader, 6), Text(reader, 7), Text(reader, 8), reader.GetString(9), Text(reader, 10),
                        reader.GetInt32(11), reader.GetDecimal(12), reader.GetDecimal(13), reader.GetString(14),
                        reader.IsDBNull(15) ? null : reader.GetFieldValue<DateOnly>(15),
                        reader.IsDBNull(16) ? null : reader.GetFieldValue<DateOnly>(16),
                        reader.IsDBNull(17) ? null : reader.GetBoolean(17),
                        reader.GetDecimal(18), Text(reader, 19), reader.GetFieldValue<DateTimeOffset>(20), reader.GetBoolean(21),
                        reader.IsDBNull(22) ? [] : reader.GetFieldValue<string[]>(22)));
                }
            }

            await using var record = EndpointHelpers.Sql(connection, transaction, """
                insert into public.customer_downloads (organization_id, downloaded_by, customers, which, file_type)
                values (@org_id, auth.uid(), @customers, @which, @file_type)
                """);
            record.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("customers", NpgsqlDbType.Integer, items.Count)
                .AddTyped("which", NpgsqlDbType.Text, request.Which)
                .AddTyped("file_type", NpgsqlDbType.Text, request.FileType);
            await record.ExecuteNonQueryAsync(cancellationToken);
            return Results.Ok(new CustomerFileResponse(items, seesOrders));
        }, cancellationToken);
    }

    private static async Task BindPeopleAsync(
        NpgsqlParameterCollection parameters,
        HttpContext http,
        Guid organizationId,
        bool seesOrders,
        Guid[]? only,
        CancellationToken cancellationToken)
    {
        var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken);
        BindPeople(parameters, organizationId, seesOrders, scope.AllFacilities ? null : scope.FacilityIds, only);
    }

    private static void BindPeople(
        NpgsqlParameterCollection parameters, Guid organizationId, bool seesOrders, Guid[]? facilityIds, Guid[]? only) => parameters
        .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
        .AddTyped("holder", NpgsqlDbType.Text, DeliveryImport.RouteHolderAccount)
        .AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount)
        .AddTyped("sees_orders", NpgsqlDbType.Boolean, seesOrders)
        .AddTyped("facility_ids", NpgsqlDbType.Array | NpgsqlDbType.Uuid, facilityIds)
        .AddTyped("only", NpgsqlDbType.Array | NpgsqlDbType.Uuid, only);

    /// <summary>
    /// A team member's name, for <c>u</c> in auth.users and <c>m</c>, their membership. Someone who left still has
    /// one. A shopper's own change has none, so their email never shows as if they were on the team.
    /// </summary>
    internal const string TeamNameSql = """
        coalesce(nullif(btrim(m.display_name), ''),
                 case when m.user_id is not null or not exists (select 1 from public.shiso_customers p where p.user_id = u.id)
                      then split_part(u.email, '@', 1) end)
        """;

    private const string OffersSql = $"""
        select o.agreed, o.how, o.since, {TeamNameSql}
        from private.customer_offers(@org_id, @only) o
        left join auth.users u on u.id = o.recorded_by
        left join public.organization_memberships m on m.user_id = u.id and m.organization_id = @org_id
        """;

    private static async Task<CustomerOffers?> ReadOffersAsync(NpgsqlDataReader reader, CancellationToken cancellationToken) =>
        await reader.ReadAsync(cancellationToken)
            ? new CustomerOffers(reader.GetBoolean(0), reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), Text(reader, 3))
            : null;

    /// <summary>Notes and what happened to a customer in one list, newest first, or only the note <paramref name="noteId"/> names.</summary>
    private static string EntriesSql(string noteId) => $"""
        select e.kind, e.note_id, e.at, e.body, e.fields, e.how, {TeamNameSql}, e.past_orders, e.past_spent
        from (
            select 'note' as kind, n.id as note_id, n.created_at as at, 3 as rank, 0::bigint as entry, n.body, null::text[] as fields,
                   null::text as how, n.created_by as actor, null::int as past_orders, null::numeric as past_spent
            from public.customer_notes n
            where n.customer_id = any(@only) and n.organization_id = @org_id and n.removed_at is null
              and ({noteId} is null or n.id = {noteId})
            union all
            select h.kind, null, h.created_at, case h.kind when 'added' then 0 else 1 end, h.id, j.name, h.fields,
                   case when h.kind = 'added' then c.created_from end, h.actor_user_id, h.past_orders, h.past_spent
            from public.customer_history h
            join public.customers c on c.id = h.customer_id and c.organization_id = h.organization_id
            left join public.customers j on j.id = h.joined_customer_id and j.organization_id = h.organization_id
            where h.customer_id = any(@only) and h.organization_id = @org_id and {noteId} is null
            union all
            select case when k.agreed then 'agreed' else 'said_no' end, null, k.created_at, 2, k.id, null, null, k.how, k.recorded_by, null, null
            from public.customer_consents k
            where k.customer_id = any(@only) and k.organization_id = @org_id and {noteId} is null
        ) e
        left join auth.users u on u.id = e.actor
        left join public.organization_memberships m on m.user_id = u.id and m.organization_id = @org_id
        order by e.at desc, e.rank desc, e.entry desc
        limit {MaxCustomerEntries}
        """;

    private static async Task<List<CustomerEntry>> ReadEntriesAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var entries = new List<CustomerEntry>();
        while (await reader.ReadAsync(cancellationToken))
        {
            entries.Add(new CustomerEntry(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetFieldValue<DateTimeOffset>(2),
                Text(reader, 3),
                reader.IsDBNull(4) ? [] : reader.GetFieldValue<string[]>(4),
                Text(reader, 5),
                Text(reader, 6),
                reader.IsDBNull(7) ? null : reader.GetInt32(7),
                reader.IsDBNull(8) ? null : reader.GetDecimal(8)));
        }

        return entries;
    }

    private static string? Text(NpgsqlDataReader reader, int at) =>
        reader.IsDBNull(at) ? null : EndpointHelpers.TrimOrNull(reader.GetString(at));
}

/// <param name="New">First order in the last 30 days.</param>
/// <param name="Repeat">Two orders or more.</param>
/// <param name="NotBack">Has ordered, but not in the last 60 days.</param>
/// <param name="Owes">Something was delivered and isn't paid.</param>
public sealed record CustomerListCounts(int All, int New, int Repeat, int NotBack, int Owes, int Archived);

/// <param name="Total">How many match the search and filters.</param>
/// <param name="ArchivedMatches">How many archived ones match the search, so nobody adds them twice.</param>
/// <param name="Counts">How many are in each group, whatever the search and filters say.</param>
/// <param name="SeesOrders">False when this person can't see orders. Every number is then zero, and sources are empty.</param>
/// <param name="Products">The names of the products the list is narrowed by.</param>
public sealed record CustomerListResponse(
    IReadOnlyList<CustomerListItem> Items,
    int Total,
    int ArchivedMatches,
    CustomerListCounts Counts,
    bool SeesOrders,
    IReadOnlyList<CustomerFilterProduct> Products);

public sealed record CustomerFilterProduct(Guid Id, string Name);

/// <param name="Source">Where they came from first: a value of <c>sales_orders.channel</c>. staff when someone added them by hand.</param>
/// <param name="Orders">How many they've had, without cancelled ones.</param>
/// <param name="Spent">What the brand got from them, less refunds.</param>
/// <param name="Owed">What's still to be paid on delivered orders.</param>
public sealed record CustomerListItem(
    Guid Id,
    string Name,
    string? CompanyName,
    string? Phone,
    string? Email,
    string? City,
    string Country,
    string? Source,
    int Orders,
    decimal Spent,
    decimal Owed,
    string Currency,
    DateOnly? LastOrderOn,
    bool IsActive,
    IReadOnlyList<CustomerTag> Tags);

/// <param name="Numbers">Null when this person can't see orders.</param>
/// <param name="Owing">Delivered orders that aren't paid, the oldest first, up to five.</param>
/// <param name="DiscountPercent">What they usually get off: their own, else their group's.</param>
/// <param name="HasLogin">They have an account in an app.</param>
/// <param name="Offers">Null when nobody asked them.</param>
/// <param name="Entries">Notes and what happened, newest first.</param>
public sealed record CustomerPageResponse(
    CustomerResponse Customer,
    string? Source,
    CustomerNumbers? Numbers,
    IReadOnlyList<CustomerOwingOrder> Owing,
    IReadOnlyList<CustomerOtherAddress> OtherAddresses,
    decimal DiscountPercent,
    string? GroupName,
    bool HasLogin,
    CustomerOffers? Offers,
    IReadOnlyList<CustomerEntry> Entries,
    IReadOnlyList<CustomerTag> Tags);

public sealed record CustomerNumbers(
    int Orders, decimal Spent, decimal? AverageOrder, decimal Owed, DateOnly? FirstOrderOn, DateOnly? LastOrderOn);

public sealed record CustomerOwingOrder(Guid Id, string OrderNumber, decimal Due, string Currency);

public sealed record CustomerOtherAddress(
    string Name, string? AddressLine1, string? AddressLine2, string? City, string? StateProvince, string? PostalCode);

/// <param name="How">shop, phone, whatsapp, form, file or app for a yes; told_us, stop, file, joined or app for a no. After stop only they can turn it on.</param>
public sealed record CustomerOffers(bool Agreed, string How, DateTimeOffset Since, string? By);

/// <param name="Kind">note, added, changed, archived, brought_back, joined, past_orders, agreed or said_no.</param>
/// <param name="Body">What a note says, or for joined the name of the record that was joined into this one.</param>
/// <param name="Fields">For changed: name, phone, email, address, billing_address, business, discount, terms, delivery_note.</param>
/// <param name="How">For agreed and said_no, as in <see cref="CustomerOffers"/>. For added: app_signup, file or shopify_file, or null.</param>
/// <param name="By">The team member who did it; null when the customer, an import or the system did.</param>
/// <param name="PastOrders">For past_orders: how many a file says they had before. Never part of their numbers here.</param>
public sealed record CustomerEntry(
    string Kind,
    Guid? NoteId,
    DateTimeOffset At,
    string? Body,
    IReadOnlyList<string> Fields,
    string? How,
    string? By,
    int? PastOrders,
    decimal? PastSpent);

public sealed record AddCustomerNoteRequest(string? Body);

public sealed record RemoveCustomerNoteRequest(bool Removed);

/// <param name="How">shop, phone, whatsapp or form. Only for a yes.</param>
public sealed record SaveCustomerOffersRequest(bool Agreed, string? How);

public sealed record CustomerDownload(DateTimeOffset At, int Customers, string Which, string FileType, string? By);

/// <param name="Filters">For shown. Without it, <paramref name="Q"/>, <paramref name="Group"/> and <paramref name="Source"/> count, as an older page sends them.</param>
public sealed record DownloadCustomersRequest(
    string? Which, string? FileType, string? Q, string? Group, string? Source, IReadOnlyList<Guid>? CustomerIds, CustomerFilters? Filters = null);

public sealed record CustomerFileResponse(IReadOnlyList<CustomerFileRow> Items, bool SeesOrders);

/// <param name="Offers">Whether they agreed to offers on WhatsApp. Null when nobody asked them.</param>
public sealed record CustomerFileRow(
    string Name,
    string? CompanyName,
    string? Phone,
    string? Email,
    string? AddressLine1,
    string? AddressLine2,
    string? City,
    string? StateProvince,
    string? PostalCode,
    string Country,
    string? Source,
    int Orders,
    decimal Spent,
    decimal Owed,
    string Currency,
    DateOnly? FirstOrderOn,
    DateOnly? LastOrderOn,
    bool? Offers,
    decimal DiscountPercent,
    string? TaxIdentifier,
    DateTimeOffset AddedAt,
    bool IsActive,
    IReadOnlyList<string> Tags);
