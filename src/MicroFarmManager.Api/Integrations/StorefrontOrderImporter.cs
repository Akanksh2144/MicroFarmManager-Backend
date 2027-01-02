using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <param name="Provider">A <see cref="StorefrontProviders"/> value.</param>
/// <param name="Follows">Its orders stay the same as in the store, so one comes in as it is now and not as it was placed.</param>
public sealed record StorefrontConnectionTarget(
    Guid Id, Guid OrganizationId, Guid FacilityId, bool AutoConfirm, string Provider, bool Follows = false)
{
    public string Label => StorefrontProviders.Label(Provider);
}

public static class StorefrontProviders
{
    public const string Shopify = "shopify";
    public const string WooCommerce = "woocommerce";

    public static string Label(string provider) => provider switch
    {
        Shopify => "Shopify",
        WooCommerce => "WooCommerce",
        _ => provider,
    };

    public static StorefrontOrder Parse(string provider, JsonElement payload, bool asItIsNow = false) => provider switch
    {
        Shopify => ShopifyOrder.Parse(payload, asItIsNow),
        WooCommerce => WooCommerceOrder.Parse(payload),
        _ => throw new InvalidOperationException($"Unknown store provider {provider}."),
    };

    /// <summary>
    /// How long "Sync now" keeps importing before it stops and asks to be run again; it must
    /// finish well inside the request timeout so the progress is saved and reported.
    /// </summary>
    public static TimeSpan SyncBudget(IConfiguration configuration) =>
        TimeSpan.FromSeconds(Math.Clamp(
            int.TryParse(configuration["Integrations:SyncBudgetSeconds"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) ? seconds : 20,
            1,
            25));
}

/// <summary>
/// Where an unfinished "Sync now" saves its progress: the store's created time of the last
/// order it finished. Both stores are asked to list oldest first, so every order not yet seen
/// was created at or after it. An order without a created time from the store stops it moving,
/// because guessing would skip orders. If the store lists an order older than one already
/// finished, its ordering cannot be trusted: the point drops to that order and never moves
/// forward again in this run.
/// </summary>
public sealed class SyncResumePoint(DateTimeOffset startedAt)
{
    private bool _stopped;
    private bool _outOfOrder;

    public DateTimeOffset? Value { get; private set; }

    public void Finished(DateTimeOffset? providerCreatedAt)
    {
        if (_stopped)
        {
            return;
        }

        if (providerCreatedAt is not { } createdAt)
        {
            _stopped = true;
            return;
        }

        var at = Clamp(createdAt);
        if (Value is null)
        {
            Value = at;
        }
        else if (at < Value)
        {
            _outOfOrder = true;
            Value = at;
        }
        else if (!_outOfOrder)
        {
            Value = at;
        }
    }

    /// <summary>Orders the run listed but stopped before; the point never passes any of them.</summary>
    public void Unfinished(IEnumerable<DateTimeOffset?> providerCreatedAts)
    {
        _stopped = true;
        foreach (var providerCreatedAt in providerCreatedAts)
        {
            if (Value is null)
            {
                return;
            }

            if (providerCreatedAt is not { } createdAt)
            {
                Value = null;
                return;
            }

            var at = Clamp(createdAt);
            if (at < Value)
            {
                Value = at;
            }
        }
    }

    private DateTimeOffset Clamp(DateTimeOffset createdAt) =>
        (createdAt > startedAt ? startedAt : createdAt).ToUniversalTime();
}

public sealed record ImportOutcome(string Status, Guid? SalesOrderId, string[] UnmatchedKeys, string? Error, bool AlreadyRecorded = false);

/// <summary>An order that cannot be imported for a reason the farm can act on; the message is shown to them.</summary>
public sealed class StorefrontImportException(string message) : Exception(message);

public static class ImportStatuses
{
    public const string Imported = "imported";
    public const string NeedsMapping = "needs_mapping";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

/// <summary>
/// Turns an online store order (Shopify or WooCommerce) into a farm sales order.
/// Runs as mfm_api without a signed-in user (webhooks), so every statement is
/// scoped to the connection's organization explicitly. Recording the store's
/// order id first makes a redelivered webhook or a repeated sync a no-op.
/// </summary>
public sealed partial class StorefrontOrderImporter(
    NpgsqlDataSource dataSource,
    IRealtimeEventService realtime,
    ILogger<StorefrontOrderImporter> logger)
{
    /// <summary>How far our total may be from the store's before the order says so.</summary>
    private const decimal RoundingRoom = 1m;

    public async Task<ImportOutcome> ImportAsync(
        StorefrontConnectionTarget connection,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        StorefrontOrder order;
        try
        {
            order = StorefrontProviders.Parse(connection.Provider, payload, connection.Follows);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            logger.LogWarning(exception, "{Provider} order payload for connection {ConnectionId} could not be read.", connection.Label, connection.Id);
            return new(ImportStatuses.Failed, null, [], $"The {connection.Label} order could not be read.");
        }

        try
        {
            return await ImportParsedAsync(connection, order, payload, cancellationToken);
        }
        catch (Exception exception) when (exception is PostgresException or StorefrontImportException)
        {
            var message = exception switch
            {
                PostgresException pg when pg.SqlState == PostgresErrorCodes.RaiseException || pg.SqlState.StartsWith("23", StringComparison.Ordinal) => pg.MessageText,
                StorefrontImportException => exception.Message,
                _ => "The order could not be saved.",
            };
            logger.LogWarning(exception, "{Provider} order {OrderId} for connection {ConnectionId} failed to import.", connection.Label, order.Id, connection.Id);
            await RecordAsync(connection, order, payload, ImportStatuses.Failed, null, [], message, cancellationToken);
            return new(ImportStatuses.Failed, null, [], message);
        }
    }

    private async Task<ImportOutcome> ImportParsedAsync(
        StorefrontConnectionTarget connection,
        StorefrontOrder order,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);

        await using (var lockCmd = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended(@key, 0))"))
        {
            lockCmd.Parameters.AddWithValue("key", $"{connection.Provider}-import:{connection.Id}:{order.Id}");
            await lockCmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var existingCmd = EndpointHelpers.Sql(conn, tx, """
            select status, sales_order_id, shop_updated_at from public.integration_order_imports
            where connection_id = @connection_id and external_order_id = @order_id
            """))
        {
            existingCmd.Parameters.AddWithValue("connection_id", connection.Id);
            existingCmd.Parameters.AddWithValue("order_id", order.Id);
            await using var reader = await existingCmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                var status = reader.GetString(0);
                var existingOrderId = reader.IsDBNull(1) ? (Guid?)null : reader.GetGuid(1);
                if (status is ImportStatuses.Imported or ImportStatuses.Skipped)
                {
                    return new(status, existingOrderId, [], null, AlreadyRecorded: true);
                }

                // Alerts can arrive late. What it was before doesn't replace what it is now.
                if (connection.Follows && !reader.IsDBNull(2) && ShopifyOrderNow.UpdatedAtOf(payload) < reader.GetFieldValue<DateTimeOffset>(2))
                {
                    return new(status, existingOrderId, [], null, AlreadyRecorded: true);
                }
            }
        }

        if (order.Cancelled)
        {
            var cancelled = $"Cancelled in {connection.Label}.";
            await UpsertImportAsync(conn, tx, connection, order, payload, ImportStatuses.Skipped, null, [], cancelled, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(ImportStatuses.Skipped, null, [], cancelled);
        }

        if (order.Lines.Count == 0 && connection.Follows)
        {
            var nothingLeft = $"Everything on it was taken off in {connection.Label}.";
            await UpsertImportAsync(conn, tx, connection, order, payload, ImportStatuses.Skipped, null, [], nothingLeft, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(ImportStatuses.Skipped, null, [], nothingLeft);
        }

        if (order.Lines.Count == 0)
        {
            var noLines = $"The {connection.Label} order has no items to fulfil.";
            await UpsertImportAsync(conn, tx, connection, order, payload, ImportStatuses.Failed, null, [], noLines, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(ImportStatuses.Failed, null, [], noLines);
        }

        var products = await ResolveProductsAsync(conn, tx, connection, order.Lines, cancellationToken);
        var unmatched = order.Lines.Where(l => !products.ContainsKey(l.Match)).Select(l => l.Key).Distinct().ToArray();
        if (unmatched.Length > 0)
        {
            await UpsertImportAsync(conn, tx, connection, order, payload, ImportStatuses.NeedsMapping, null, unmatched, null, cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new(ImportStatuses.NeedsMapping, null, unmatched, null);
        }

        var facility = await LoadFacilityAsync(conn, tx, connection, cancellationToken);
        var customerId = await FindOrCreateCustomerAsync(conn, tx, connection, order, facility, cancellationToken);
        var salesOrderId = await SaveOrderAsync(conn, tx, connection, order, facility, customerId, products, cancellationToken);

        await UpsertImportAsync(conn, tx, connection, order, payload, ImportStatuses.Imported, salesOrderId, [], null, cancellationToken);
        await tx.CommitAsync(cancellationToken);

        realtime.Publish(connection.OrganizationId, "order.created", new { orderId = salesOrderId, facilityId = connection.FacilityId, source = connection.Provider });
        return new(ImportStatuses.Imported, salesOrderId, [], null);
    }

    internal sealed record FarmProduct(Guid Id, string Sku);

    private sealed record FacilityInfo(string? Line1, string? City, string? PostalCode, string Country, DateOnly Today);

    /// <summary>The products an order's lines are linked to. Ones that aren't linked are left out.</summary>
    internal static async Task<Dictionary<(string Key, string? ItemId), FarmProduct>> ResolveProductsAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StorefrontConnectionTarget connection,
        IEnumerable<StorefrontLine> orderLines,
        CancellationToken cancellationToken)
    {
        var lines = orderLines.Select(l => l.Match).Distinct().ToArray();
        var result = new Dictionary<(string Key, string? ItemId), FarmProduct>();

        // What the item was linked to wins, because two items can share a SKU. One that somebody unlinked or
        // skipped waits for them. Then a remembered mapping wins over a SKU match, so a farm can point a
        // store SKU at a different product than the one sharing its code.
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select k.key, k.item_id, p.id, p.sku
            from unnest(@keys, @item_ids) as k(key, item_id)
            left join public.integration_shop_items s
              on s.connection_id = @connection_id and s.variant_id = k.item_id
            left join public.integration_product_mappings m
              on m.connection_id = @connection_id and m.external_key = k.key
            join public.products p
              on p.organization_id = @org_id and p.is_active and p.loose_unit is null
             and p.id = case
                   when s.product_id is not null then s.product_id
                   when s.decided and s.gone_at is null then null
                   else coalesce(m.product_id, (
                       select p2.id from public.products p2
                       where p2.organization_id = @org_id and p2.sku = k.key and p2.is_active)) end
            """);
        cmd.Parameters.AddWithValue("keys", lines.Select(l => l.Key).ToArray());
        cmd.Parameters.AddTyped("item_ids", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.ItemId).ToArray());
        cmd.Parameters.AddWithValue("connection_id", connection.Id);
        cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            result[(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1))] = new(reader.GetGuid(2), reader.GetString(3));
        }

        return result;
    }

    private static async Task<FacilityInfo> LoadFacilityAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StorefrontConnectionTarget connection,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            select f.address_line1, f.city, f.postal_code, f.country::text,
                   (now() at time zone coalesce(nullif(f.timezone, ''), 'UTC'))::date
            from public.facilities f
            where f.id = @facility_id and f.organization_id = @org_id
            """);
        cmd.Parameters.AddWithValue("facility_id", connection.FacilityId);
        cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new StorefrontImportException($"The facility {connection.Label} orders go to no longer exists.");
        }

        return new(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.GetString(3).Trim(),
            reader.GetFieldValue<DateOnly>(4));
    }

    private static async Task<Guid> FindOrCreateCustomerAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StorefrontConnectionTarget connection,
        StorefrontOrder order,
        FacilityInfo facility,
        CancellationToken cancellationToken)
    {
        var email = order.Email is { } e && EmailPattern().IsMatch(e) ? e.ToLowerInvariant() : null;
        var name = Clip(order.CustomerName ?? email ?? $"{connection.Label} customer {order.Name}", 150)!;

        // By email, then by phone. A name alone is a weak sign, so it only counts for an order without an email, and
        // never for someone who has another number.
        await using (var find = EndpointHelpers.Sql(conn, tx, """
            select coalesce(
                private.find_customer(@org_id, null, @email, @name),
                private.find_customer(@org_id, private.phone_key(@phone), @email, @name),
                (select c.id from public.customers c
                 where c.organization_id = @org_id and @email::text is null
                   and c.customer_type = 'direct_consumer' and lower(c.name) = lower(@name)
                   and c.joined_into is null
                   and c.account_number is distinct from @walk_in and c.account_number is distinct from @holder
                   and coalesce(private.phone_key(c.phone) = private.phone_key(@phone), true)
                 order by c.is_active desc, c.created_at
                 limit 1))
            """))
        {
            find.Parameters.AddWithValue("org_id", connection.OrganizationId);
            find.Parameters.AddTyped("email", NpgsqlDbType.Text, email);
            find.Parameters.AddTyped("phone", NpgsqlDbType.Text, order.Phone);
            find.Parameters.AddTyped("name", NpgsqlDbType.Text, name);
            find.Parameters.AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount);
            find.Parameters.AddTyped("holder", NpgsqlDbType.Text, DeliveryImport.RouteHolderAccount);
            if (await find.ExecuteScalarAsync(cancellationToken) is Guid existing)
            {
                return existing;
            }
        }

        var address = DeliveryAddress(order, facility);
        await using var insert = EndpointHelpers.Sql(conn, tx, """
            insert into public.customers (
                organization_id, name, customer_type, contact_name, email, phone, currency,
                delivery_address_line1, delivery_address_line2, delivery_city, delivery_state_province,
                delivery_postal_code, delivery_country, notes)
            values (
                @org_id, @name, 'direct_consumer', @name, @email, @phone, @currency,
                @line1, @line2, @city, @province, @postal, @country, @notes)
            returning id
            """);
        insert.Parameters.AddWithValue("org_id", connection.OrganizationId);
        insert.Parameters.AddWithValue("name", name);
        insert.Parameters.AddTyped("email", NpgsqlDbType.Varchar, email);
        insert.Parameters.AddTyped("phone", NpgsqlDbType.Varchar, Clip(order.Phone, 50));
        insert.Parameters.AddWithValue("currency", order.Currency);
        insert.Parameters.AddWithValue("notes", $"Created from a {connection.Label} order.");
        AddAddress(insert.Parameters, address);
        return (Guid)(await insert.ExecuteScalarAsync(cancellationToken))!;
    }

    /// <summary>Saves it like every other order, at the prices the store charged.</summary>
    private static async Task<Guid> SaveOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StorefrontConnectionTarget connection,
        StorefrontOrder order,
        FacilityInfo facility,
        Guid customerId,
        Dictionary<(string Key, string? ItemId), FarmProduct> products,
        CancellationToken cancellationToken)
    {
        var isWooCommerce = connection.Provider == StorefrontProviders.WooCommerce;
        var items = order.Lines.Select(line => Item(line, products[line.Match])).ToList();
        var charge = DeliveryCharge(order);
        var priced = OrderPlacement.Total(items, charge.Amount, deliveryTaxPercent: charge.TaxPercent);
        var salesOrderId = Guid.NewGuid();
        await OrderPlacement.SaveAsync(conn, tx, new NewOrder
        {
            Id = salesOrderId,
            OrganizationId = connection.OrganizationId,
            FacilityId = connection.FacilityId,
            CustomerId = customerId,
            NumberPrefix = isWooCommerce ? OrderNumbers.WooCommerce : OrderNumbers.Shopify,
            Channel = connection.Provider,
            Status = connection.AutoConfirm ? SalesOrderStatus.Confirmed : SalesOrderStatus.Draft,
            PaymentStatus = order.PaymentStatus,
            // What a store we follow gave back comes in right after, one refund at a time.
            Refunded = connection.Follows ? 0m
                : order.PaymentStatus == OrderPaymentStatus.Refunded ? priced.Total : Math.Min(order.Refunded, priced.Total),
            PaymentMethod = order.CashOnDelivery ? "cod" : null,
            OrderDate = facility.Today,
            DeliveryDate = facility.Today.AddDays(1),
            Currency = order.Currency,
            Address = WhereTo(connection, order, facility),
            CustomerNotes = order.Note,
            InternalNotes = Note(connection, order, charge.HasFees, priced.Total),
            Priced = priced,
        }, cancellationToken);
        return salesOrderId;
    }

    /// <summary>A line of the store's order, at the price the store charged.</summary>
    internal static OrderItem Item(StorefrontLine line, FarmProduct product) => new(
        product.Id,
        SalesOrderLineKinds.Product,
        line.Title,
        product.Sku,
        line.Quantity,
        OrderAmounts.Line(line.Quantity, line.UnitPrice, line.TaxRatePercent, line.DiscountPercent, line.PriceIncludesTax),
        Note: null,
        line.LineId);

    /// <summary>Who the order goes to and where, as it's kept here.</summary>
    internal static async Task<OrderAddress> WhereToAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, StorefrontConnectionTarget connection, StorefrontOrder order, CancellationToken cancellationToken) =>
        WhereTo(connection, order, await LoadFacilityAsync(conn, tx, connection, cancellationToken));

    private static OrderAddress WhereTo(StorefrontConnectionTarget connection, StorefrontOrder order, FacilityInfo facility)
    {
        var address = DeliveryAddress(order, facility);
        return new(
            Clip(order.Address?.Name ?? order.CustomerName ?? order.Email ?? $"{connection.Label} customer", 150)!,
            Clip(order.Phone, 50),
            order.Email is { } e && EmailPattern().IsMatch(e) ? Clip(e, 255) : null,
            address.Line1,
            address.Line2,
            address.City,
            address.Province,
            address.PostalCode,
            address.Country,
            Instructions: null);
    }

    /// <summary>
    /// Delivery and the store's other fees in one, because an order has one line for them. Fees that take off more than
    /// there is to take it from are left out, and the note then says what the store's own total was.
    /// </summary>
    internal static (decimal Amount, decimal TaxPercent, bool HasFees) DeliveryCharge(StorefrontOrder order)
    {
        var fees = order.Fees.Where(f => f.Amount != 0m).ToList();
        var charges = order.Delivery.Concat(fees).ToList();
        var amount = charges.Sum(c => c.Amount);
        if (fees.Count > 0 && amount < 0m)
        {
            (charges, fees) = ([.. order.Delivery], []);
            amount = charges.Sum(c => c.Amount);
        }

        var tax = charges.Sum(c => c.Tax);
        var percent = tax > 0m && amount > tax ? Math.Clamp(Math.Round(tax / (amount - tax) * 100m, 2), 0m, 100m) : 0m;
        return (amount, percent, fees.Count > 0);
    }

    private static string Note(StorefrontConnectionTarget connection, StorefrontOrder order, bool hasFees, decimal total)
    {
        var note = $"Imported from {connection.Label} order {order.Name}.";
        if (hasFees)
        {
            var fees = order.Fees.Where(f => f.Amount != 0m).Select(f => $"{Clip(f.Name, 60)} ({EndpointHelpers.MoneyText(f.Amount, order.Currency)})");
            note += $" The delivery charge includes: {string.Join(", ", fees)}.";
        }

        // Tips and the like have no place on an order here. A few paise are only rounding.
        return order.Total is { } theirs && Math.Abs(theirs - total) > RoundingRoom
            ? $"{note} The customer's total in {connection.Label} is {EndpointHelpers.MoneyText(theirs, order.Currency)}."
            : note;
    }

    private sealed record Address(string Line1, string? Line2, string City, string? Province, string PostalCode, string Country);

    /// <summary>The store's address, else the facility's: pickup orders have no shipping address.</summary>
    private static Address DeliveryAddress(StorefrontOrder order, FacilityInfo facility)
    {
        var a = order.Address;
        var country = a?.CountryCode is { Length: 2 } code && code.All(char.IsAsciiLetterUpper) ? code : facility.Country;
        return new(
            Clip(a?.Line1, 255) ?? Clip(facility.Line1, 255) ?? "Store pickup",
            Clip(a?.Line2, 255),
            Clip(a?.City, 100) ?? Clip(facility.City, 100) ?? "Pickup",
            Clip(a?.Province, 100),
            Clip(a?.PostalCode, 20) ?? Clip(facility.PostalCode, 20) ?? "",
            country);
    }

    private static void AddAddress(NpgsqlParameterCollection parameters, Address address)
    {
        parameters.AddWithValue("line1", address.Line1);
        parameters.AddTyped("line2", NpgsqlDbType.Varchar, address.Line2);
        parameters.AddWithValue("city", address.City);
        parameters.AddTyped("province", NpgsqlDbType.Varchar, address.Province);
        parameters.AddWithValue("postal", address.PostalCode);
        parameters.AddWithValue("country", address.Country);
    }

    private static async Task UpsertImportAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        StorefrontConnectionTarget connection,
        StorefrontOrder order,
        JsonElement payload,
        string status,
        Guid? salesOrderId,
        string[] unmatched,
        string? error,
        CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(conn, tx, """
            insert into public.integration_order_imports (
                organization_id, connection_id, external_order_id, external_order_name, status,
                sales_order_id, payload, unmatched_keys, error, imported_at, shop_updated_at, follow_at)
            values (@org_id, @connection_id, @order_id, @order_name, @status,
                    @sales_order_id, @payload, @unmatched, @error,
                    case when @status = 'imported' then now() end, @updated_at,
                    -- It's followed at once. This is for when the server stops in between.
                    case when @status = 'imported' and @follows then now() + interval '1 minute' end)
            on conflict (connection_id, external_order_id) do update set
                shop_updated_at = excluded.shop_updated_at,
                follow_at = excluded.follow_at,
                status = excluded.status,
                sales_order_id = excluded.sales_order_id,
                payload = excluded.payload,
                unmatched_keys = excluded.unmatched_keys,
                error = excluded.error,
                imported_at = excluded.imported_at
            """);
        cmd.Parameters.AddWithValue("org_id", connection.OrganizationId);
        cmd.Parameters.AddWithValue("connection_id", connection.Id);
        cmd.Parameters.AddWithValue("order_id", order.Id);
        cmd.Parameters.AddWithValue("order_name", Clip(order.Name, 64)!);
        cmd.Parameters.AddWithValue("status", status);
        cmd.Parameters.AddTyped("sales_order_id", NpgsqlDbType.Uuid, salesOrderId);
        cmd.Parameters.AddTyped("payload", NpgsqlDbType.Jsonb, payload.GetRawText());
        cmd.Parameters.AddWithValue("unmatched", unmatched);
        cmd.Parameters.AddWithValue("follows", connection.Follows);
        cmd.Parameters.AddTyped("updated_at", NpgsqlDbType.TimestampTz, connection.Follows ? ShopifyOrderNow.UpdatedAtOf(payload) : null);
        cmd.Parameters.AddTyped("error", NpgsqlDbType.Text, Clip(error, 1000));
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task RecordAsync(
        StorefrontConnectionTarget connection,
        StorefrontOrder order,
        JsonElement payload,
        string status,
        Guid? salesOrderId,
        string[] unmatched,
        string? error,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await UpsertImportAsync(conn, tx, connection, order, payload, status, salesOrderId, unmatched, error, cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length > max ? trimmed[..max] : trimmed;
    }

    [GeneratedRegex("^[a-z0-9._%+-]+@[a-z0-9.-]+\\.[a-z]{2,}$", RegexOptions.IgnoreCase)]
    private static partial Regex EmailPattern();
}
