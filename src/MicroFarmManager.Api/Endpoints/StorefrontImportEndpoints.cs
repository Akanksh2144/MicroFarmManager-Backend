using System.Security.Claims;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// What every online store connection shares once orders arrive: the import
/// queue, remembering which farm product a store item is, retrying and
/// skipping waiting orders, and the numbers shown on the connection.
/// </summary>
public static class StorefrontImportEndpoints
{
    private const int MaxRetryImports = 200;

    public sealed record MappingInput(string? ExternalKey, string? ExternalTitle, Guid ProductId);

    public sealed record MappingsRequest(IReadOnlyList<MappingInput>? Mappings);

    public sealed record RetryResult(int Attempted, int Imported, int NeedsMapping, int Failed);

    public sealed record ImportSummary(long NeedsMapping, long Failed, long Imported, IReadOnlyList<object> RecentOrders);

    /// <summary>Maps <c>/imports</c>, <c>/mappings</c> and the retry and skip routes onto a provider's group.</summary>
    public static RouteGroupBuilder MapStorefrontImportRoutes(this RouteGroupBuilder group, string provider)
    {
        var label = StorefrontProviders.Label(provider);

        // An old panel tab still asks for this. Products come in through /api/v1/product-imports now.
        group.MapPost("/catalog", () => Results.Problem(
            title: "This moved",
            detail: provider == StorefrontProviders.Shopify
                ? "Bringing in products is on the Products page now. Reload this page to see it."
                : $"Bringing in products from {label} is off for now. Your {label} orders still arrive.",
            statusCode: StatusCodes.Status409Conflict)).RequirePermission("crops:manage");

        group.MapGet("/imports", async (
            string? status,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var filter = string.IsNullOrWhiteSpace(status) ? ImportStatuses.NeedsMapping : status.Trim();
            if (filter is not (ImportStatuses.NeedsMapping or ImportStatuses.Failed or ImportStatuses.Imported or ImportStatuses.Skipped or "all"))
            {
                return EndpointHelpers.Invalid(nameof(status), "Expected needs_mapping, failed, imported, skipped or all.");
            }

            var connection = await LoadTargetAsync(dataSource, tenant.FarmId.Value, provider, cancellationToken);
            if (connection is null)
            {
                return Results.Ok(Array.Empty<object>());
            }

            var items = new List<object>();
            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                select id, external_order_id, external_order_name, status, sales_order_id, payload,
                       unmatched_keys, error, received_at, imported_at
                from public.integration_order_imports
                where connection_id = @connection_id and (@status = 'all' or status = @status)
                order by received_at desc
                limit 100
                """;
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            cmd.Parameters.AddWithValue("status", filter);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var unmatched = reader.GetFieldValue<string[]>(6);
                items.Add(new
                {
                    id = reader.GetGuid(0),
                    externalOrderId = reader.GetString(1),
                    externalOrderName = reader.IsDBNull(2) ? null : reader.GetString(2),
                    status = reader.GetString(3),
                    salesOrderId = reader.IsDBNull(4) ? (Guid?)null : reader.GetGuid(4),
                    unmatchedItems = UnmatchedItems(provider, reader.GetString(5), unmatched),
                    error = reader.IsDBNull(7) ? null : reader.GetString(7),
                    receivedAt = reader.GetFieldValue<DateTimeOffset>(8),
                    importedAt = reader.IsDBNull(9) ? (DateTimeOffset?)null : reader.GetFieldValue<DateTimeOffset>(9),
                });
            }

            return Results.Ok(items);
        }).RequirePermission("orders:view");

        group.MapPost("/mappings", async (
            ClaimsPrincipal user,
            [FromBody] MappingsRequest request,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] StorefrontOrderImporter importer,
            CancellationToken cancellationToken) =>
        {
            var mappings = request.Mappings ?? [];
            if (mappings.Count is 0 or > 200)
            {
                return EndpointHelpers.Invalid("mappings", "Send between 1 and 200 mappings.");
            }

            if (mappings.Any(m => string.IsNullOrWhiteSpace(m.ExternalKey) || m.ExternalKey.Trim().Length > 255 || m.ProductId == Guid.Empty))
            {
                return EndpointHelpers.Invalid("mappings", $"Each mapping needs a {label} item key and a product.");
            }

            var orgId = tenant.FarmId.Value;
            var connection = await LoadTargetAsync(dataSource, orgId, provider, cancellationToken);
            if (connection is null)
            {
                return NotConnected(label);
            }

            await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
            await using (var tx = await conn.BeginTransactionAsync(cancellationToken))
            {
                var productIds = mappings.Select(m => m.ProductId).Distinct().ToArray();
                await using (var check = EndpointHelpers.Sql(conn, tx, """
                    select count(*) from public.products
                    where organization_id = @org_id and id = any(@ids) and is_active and loose_unit is null
                    """))
                {
                    check.Parameters.AddWithValue("org_id", orgId);
                    check.Parameters.AddWithValue("ids", productIds);
                    if ((long)(await check.ExecuteScalarAsync(cancellationToken))! != productIds.Length)
                    {
                        return EndpointHelpers.Invalid("mappings", "Pick active products from your catalog.");
                    }
                }

                foreach (var mapping in mappings)
                {
                    await using var upsert = EndpointHelpers.Sql(conn, tx, """
                        insert into public.integration_product_mappings
                            (connection_id, organization_id, external_key, external_title, product_id)
                        values (@connection_id, @org_id, @key, @title, @product_id)
                        on conflict (connection_id, external_key) do update set
                            external_title = coalesce(excluded.external_title, public.integration_product_mappings.external_title),
                            product_id = excluded.product_id
                        """);
                    upsert.Parameters.AddWithValue("connection_id", connection.Id);
                    upsert.Parameters.AddWithValue("org_id", orgId);
                    upsert.Parameters.AddWithValue("key", mapping.ExternalKey!.Trim());
                    upsert.Parameters.AddWithValue("title", (object?)Clip(mapping.ExternalTitle, 255) ?? DBNull.Value);
                    upsert.Parameters.AddWithValue("product_id", mapping.ProductId);
                    await upsert.ExecuteNonQueryAsync(cancellationToken);
                }

                await ShopItemLinks.FollowAsync(
                    conn, tx, connection.Id, [.. mappings.Select(m => m.ExternalKey!.Trim())], OrganizationAuthorization.CallerId(user), cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }

            var retried = await RetryImportsAsync(dataSource, importer, connection, [ImportStatuses.NeedsMapping], null, cancellationToken);
            return Results.Ok(retried);
        }).RequirePermission("orders:create");

        group.MapPost("/imports/{id:guid}/retry", async (
            Guid id,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] StorefrontOrderImporter importer,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadTargetAsync(dataSource, tenant.FarmId.Value, provider, cancellationToken);
            if (connection is null)
            {
                return NotConnected(label);
            }

            var retried = await RetryImportsAsync(
                dataSource, importer, connection, [ImportStatuses.NeedsMapping, ImportStatuses.Failed], id, cancellationToken);
            return retried.Attempted == 0
                ? EndpointHelpers.NotFound($"No waiting {label} order with that id.")
                : Results.Ok(retried);
        }).RequirePermission("orders:create");

        group.MapPost("/imports/{id:guid}/skip", async (
            Guid id,
            [FromServices] ITenantContext tenant,
            [FromServices] NpgsqlDataSource dataSource,
            CancellationToken cancellationToken) =>
        {
            var connection = await LoadTargetAsync(dataSource, tenant.FarmId.Value, provider, cancellationToken);
            if (connection is null)
            {
                return NotConnected(label);
            }

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                update public.integration_order_imports
                set status = 'skipped', error = 'Skipped by the farm.'
                where id = @id and connection_id = @connection_id and status in ('needs_mapping', 'failed')
                """;
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            return await cmd.ExecuteNonQueryAsync(cancellationToken) == 0
                ? EndpointHelpers.NotFound($"No waiting {label} order with that id.")
                : Results.NoContent();
        }).RequirePermission("orders:create");

        return group;
    }

    public static IResult NotConnected(string label) => EndpointHelpers.NotFound($"{label} is not connected.");

    /// <summary>The farm's chosen facility when it is active, else its primary active facility.</summary>
    public static async Task<Guid?> ResolveFacilityAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid? requested,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select id from public.facilities
            where organization_id = @org_id and is_active and (@requested::uuid is null or id = @requested)
            order by is_primary desc, created_at
            limit 1
            """;
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddTyped("requested", NpgsqlDbType.Uuid, requested);
        return await cmd.ExecuteScalarAsync(cancellationToken) as Guid?;
    }

    /// <summary>The API's public address, which stores call back and deliver webhooks to.</summary>
    public static string PublicBaseUrl(HttpContext http, IConfiguration configuration)
    {
        var configured = EndpointHelpers.TrimOrNull(configuration["Integrations:PublicBaseUrl"]);
        return (configured ?? $"{http.Request.Scheme}://{http.Request.Host}").TrimEnd('/');
    }

    /// <summary>The request body, or null when it is larger than <paramref name="maxBytes"/>.</summary>
    public static async Task<byte[]?> ReadBodyAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Counts by import status and the five latest imported orders, for the connection status.</summary>
    public static async Task<ImportSummary> SummaryAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken)
    {
        long needsMapping = 0, failed = 0, imported = 0;
        var recentOrders = new List<object>();
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select count(*) filter (where status = 'needs_mapping'),
                       count(*) filter (where status = 'failed'),
                       count(*) filter (where status = 'imported')
                from public.integration_order_imports
                where connection_id = @id
                """;
            cmd.Parameters.AddWithValue("id", connectionId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                needsMapping = reader.GetInt64(0);
                failed = reader.GetInt64(1);
                imported = reader.GetInt64(2);
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                select i.external_order_name, s.id, coalesce(c.name, s.delivery_recipient_name),
                       s.total_amount, s.currency, s.status::text, coalesce(i.imported_at, i.received_at)
                from public.integration_order_imports i
                join public.sales_orders s on s.id = i.sales_order_id and s.organization_id = i.organization_id
                left join public.customers c on c.id = s.customer_id and c.organization_id = s.organization_id
                where i.connection_id = @id and i.status = 'imported'
                order by coalesce(i.imported_at, i.received_at) desc
                limit 5
                """;
            cmd.Parameters.AddWithValue("id", connectionId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                recentOrders.Add(new
                {
                    name = reader.GetString(0),
                    salesOrderId = reader.GetGuid(1),
                    customerName = reader.IsDBNull(2) ? null : reader.GetString(2),
                    totalAmount = reader.GetDecimal(3),
                    currency = reader.GetString(4).Trim(),
                    status = reader.GetString(5),
                    importedAt = reader.GetFieldValue<DateTimeOffset>(6),
                });
            }
        }

        return new(needsMapping, failed, imported, recentOrders);
    }

    public static async Task<StorefrontConnectionTarget?> LoadTargetAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        string provider,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select id, facility_id, auto_confirm, provider = 'shopify' and location_id is not null from public.integration_connections
            where organization_id = @org_id and provider = @provider and disconnected_at is null
            """;
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("provider", provider);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new StorefrontConnectionTarget(reader.GetGuid(0), organizationId, reader.GetGuid(1), reader.GetBoolean(2), provider, reader.GetBoolean(3))
            : null;
    }

    /// <param name="withItems">Only the orders that have one of these items, by their numbers in the store. Null for all of them.</param>
    internal static async Task<RetryResult> RetryImportsAsync(
        NpgsqlDataSource dataSource,
        StorefrontOrderImporter importer,
        StorefrontConnectionTarget connection,
        string[] statuses,
        Guid? importId,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? withItems = null)
    {
        var payloads = new List<string>();
        await using (var conn = await dataSource.OpenConnectionAsync(cancellationToken))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                select payload::text from public.integration_order_imports
                where connection_id = @connection_id and status = any(@statuses)
                  and (@import_id::uuid is null or id = @import_id)
                  and (@lines::jsonb[] is null or payload -> 'line_items' @> any(@lines))
                order by received_at
                limit {MaxRetryImports}
                """;
            cmd.Parameters.AddWithValue("connection_id", connection.Id);
            cmd.Parameters.AddWithValue("statuses", statuses);
            cmd.Parameters.AddTyped("import_id", NpgsqlDbType.Uuid, importId);
            cmd.Parameters.AddTyped("lines", NpgsqlDbType.Array | NpgsqlDbType.Jsonb, withItems is null ? null : ShopItemLinks.OrdersWith(withItems));
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                payloads.Add(reader.GetString(0));
            }
        }

        int imported = 0, needsMapping = 0, failed = 0;
        foreach (var payload in payloads)
        {
            using var document = JsonDocument.Parse(payload);
            var outcome = await importer.ImportAsync(connection, document.RootElement, cancellationToken);
            switch (outcome.Status)
            {
                case ImportStatuses.Imported:
                    imported++;
                    break;
                case ImportStatuses.NeedsMapping:
                    needsMapping++;
                    break;
                case ImportStatuses.Failed:
                    failed++;
                    break;
            }
        }

        return new RetryResult(payloads.Count, imported, needsMapping, failed);
    }

    private static object[] UnmatchedItems(string provider, string payloadJson, string[] unmatchedKeys)
    {
        if (unmatchedKeys.Length == 0)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var order = StorefrontProviders.Parse(provider, document.RootElement);
            return unmatchedKeys
                .Select(key =>
                {
                    var line = order.Lines.FirstOrDefault(l => l.Key == key);
                    return (object)new
                    {
                        key,
                        title = line?.Title ?? key,
                        sku = line?.Sku,
                        quantity = order.Lines.Where(l => l.Key == key).Sum(l => l.Quantity),
                    };
                })
                .ToArray();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return unmatchedKeys.Select(key => (object)new { key, title = key, sku = (string?)null, quantity = 0m }).ToArray();
        }
    }

    private static string? Clip(string? value, int max)
    {
        var trimmed = EndpointHelpers.TrimOrNull(value);
        return trimmed is not null && trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
