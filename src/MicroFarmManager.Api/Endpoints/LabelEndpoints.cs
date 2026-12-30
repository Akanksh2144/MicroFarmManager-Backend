using System.Globalization;
using System.Text.Json;
using MicroFarmManager.Api.Labels;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Tray labels for batches and pack labels for packaged stock, rendered as one
/// PDF that the web and the ops app print, download or share. The farm keeps
/// one set of label defaults; a print may override them without saving.
/// </summary>
public static class LabelEndpoints
{
    public const int MaxItems = 200;
    public const int MaxCopies = 500;
    public const int MaxLabels = 2000;

    private static readonly string[] TrayPermissions = ["production:batch_view"];

    private static readonly string[] PackPermissions = ["inventory:view", "orders:view", "orders:fulfill", "production:batch_view"];

    private static readonly JsonSerializerOptions StoredJson = new(JsonSerializerDefaults.Web);

    public sealed record LabelRenderItem(Guid Id, int Copies);

    public sealed record LabelRenderRequest(
        string? Kind,
        IReadOnlyList<LabelRenderItem>? Items,
        LabelLayoutInput? Layout,
        bool? OnePerPage);

    public static IEndpointRouteBuilder MapLabelEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/labels").RequireAuthorization().RequireActiveMember();

        group.MapGet("/settings", async (
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
            Results.Ok(await LoadSettingsAsync(dataSource, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false)))
        .WithName("GetLabelSettings")
        .RequirePermission(PackPermissions);

        group.MapPut("/settings", async (
            LabelSettingsInput request,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] ICallerContext caller,
            CancellationToken cancellationToken) =>
        {
            var current = await LoadSettingsAsync(dataSource, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false);
            var tray = LabelOptions.Apply(LabelKind.Tray, request.Tray, current.Tray);
            if (tray.Error is not null)
            {
                return EndpointHelpers.Invalid("tray", tray.Error);
            }

            var pack = LabelOptions.Apply(LabelKind.Pack, request.Pack, current.Pack);
            if (pack.Error is not null)
            {
                return EndpointHelpers.Invalid("pack", pack.Error);
            }

            var settings = new LabelSettings(tray.Layout, pack.Layout, request.OnePerPage ?? current.OnePerPage);

            await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                insert into public.label_settings (organization_id, settings, updated_by)
                values (@org, @settings, @user)
                on conflict (organization_id) do update
                    set settings = excluded.settings, updated_by = excluded.updated_by
                """;
            cmd.Parameters.AddWithValue("org", tenant.FarmId.Value);
            cmd.Parameters.Add(new NpgsqlParameter("settings", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(settings, StoredJson) });
            cmd.Parameters.Add(new NpgsqlParameter("user", NpgsqlDbType.Uuid) { Value = (object?)caller.UserId ?? DBNull.Value });
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            return Results.Ok(settings);
        })
        .WithName("UpdateLabelSettings")
        .RequirePermission("organization:manage");

        group.MapPost("/render", async (
            LabelRenderRequest request,
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] NpgsqlDataSource dataSource,
            [FromServices] ITenantContext tenant,
            [FromServices] IPermissionChecker permissions,
            [FromServices] IConfiguration configuration,
            CancellationToken cancellationToken) =>
        {
            if (!LabelOptions.TryParseKind(request.Kind, out var kind))
            {
                return EndpointHelpers.Invalid("kind", "Kind must be 'tray' or 'pack'.");
            }

            if (!await permissions.HasAnyPermissionAsync(kind == LabelKind.Tray ? TrayPermissions : PackPermissions, cancellationToken).ConfigureAwait(false))
            {
                return Results.Forbid();
            }

            var items = request.Items ?? [];
            if (items.Count is 0 or > MaxItems)
            {
                return EndpointHelpers.Invalid("items", $"Pick between 1 and {MaxItems} items.");
            }

            if (items.Any(item => item.Copies is < 1 or > MaxCopies))
            {
                return EndpointHelpers.Invalid("items", $"Copies must be between 1 and {MaxCopies}.");
            }

            if (items.Sum(item => item.Copies) > MaxLabels)
            {
                return EndpointHelpers.Invalid("items", $"Print at most {MaxLabels} labels at a time.");
            }

            var settings = await LoadSettingsAsync(dataSource, tenant.FarmId.Value, cancellationToken).ConfigureAwait(false);
            var (layout, error) = LabelOptions.Apply(kind, request.Layout, LabelOptions.For(settings, kind));
            if (error is not null)
            {
                return EndpointHelpers.Invalid("layout", error);
            }

            var organization = await db.Organizations.AsNoTracking()
                .Select(o => new { o.Name, o.Timezone, o.MeasurementSystem })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (organization is null)
            {
                return Results.NotFound();
            }

            var farm = new FarmFormat(organization.Name, organization.Timezone, organization.MeasurementSystem != "imperial");
            var scope = await FacilityAccess.GetScopeAsync(http, cancellationToken).ConfigureAwait(false);
            var ids = items.Select(item => item.Id).Distinct().ToList();
            var contents = kind == LabelKind.Tray
                ? await TrayLabelsAsync(db, dataSource, scope, ids, layout, farm, LinkBase(configuration), cancellationToken).ConfigureAwait(false)
                : await PackLabelsAsync(db, scope, ids, layout, farm, cancellationToken).ConfigureAwait(false);

            var missing = ids.FirstOrDefault(id => !contents.ContainsKey(id));
            if (missing != Guid.Empty)
            {
                return EndpointHelpers.NotFound($"{(kind == LabelKind.Tray ? "Batch" : "Packaged stock")} {missing} was not found.");
            }

            var labels = new List<LabelContent>();
            foreach (var item in items)
            {
                for (var copy = 1; copy <= item.Copies; copy++)
                {
                    labels.Add(contents[item.Id](copy, item.Copies));
                }
            }

            var pdf = LabelPdf.Render(labels, layout, request.OnePerPage ?? settings.OnePerPage, farm.Metric ? SheetSize.A4 : SheetSize.Letter);
            return Results.File(pdf, "application/pdf", kind == LabelKind.Tray ? "tray-labels.pdf" : "pack-labels.pdf");
        })
        .WithName("RenderLabels")
        .RequirePermission(PackPermissions);

        return app;
    }

    private sealed record FarmFormat(string Name, string TimeZone, bool Metric)
    {
        public string Day(DateOnly date) =>
            date.ToString(Metric ? "d MMM" : "MMM d", CultureInfo.InvariantCulture);

        public string Day(DateTimeOffset instant) => Day(FarmClock.DateInZone(instant, TimeZone));

        public string Grams(decimal grams) => Metric
            ? $"{grams.ToString("0.#", CultureInfo.InvariantCulture)} g"
            : $"{(grams / 28.3495m).ToString("0.#", CultureInfo.InvariantCulture)} oz ({grams.ToString("0", CultureInfo.InvariantCulture)} g)";
    }

    /// <summary>A label for copy <c>n</c> of <c>total</c>.</summary>
    private delegate LabelContent LabelFactory(int copy, int total);

    private static async Task<Dictionary<Guid, LabelFactory>> TrayLabelsAsync(
        MicroFarmDbContext db,
        NpgsqlDataSource dataSource,
        FacilityAccessScope scope,
        List<Guid> ids,
        LabelLayout layout,
        FarmFormat farm,
        string? linkBase,
        CancellationToken cancellationToken)
    {
        var batches = await db.Batches.AsNoTracking()
            .Where(batch => ids.Contains(batch.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        batches = batches.Where(batch => scope.Allows(batch.FacilityId)).ToList();

        var seedLots = new Dictionary<Guid, string>();
        if (layout.Fields.Contains("seed_lot"))
        {
            var used = await db.InventoryTransactions.AsNoTracking()
                .Where(t => t.BatchId != null && ids.Contains(t.BatchId.Value) && t.SeedLotId != null)
                .Join(db.SeedLots.AsNoTracking(), t => t.SeedLotId, lot => (Guid?)lot.Id, (t, lot) => new { BatchId = t.BatchId!.Value, lot.LotNumber })
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            seedLots = used.GroupBy(u => u.BatchId)
                .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(u => u.LotNumber).Order(StringComparer.Ordinal)));
        }

        var locations = new Dictionary<Guid, string>();
        if (layout.Fields.Contains("location") && batches.Count > 0)
        {
            var facilityIds = batches.Select(batch => batch.FacilityId).Distinct().ToList();
            var facilities = await db.Facilities.AsNoTracking()
                .Where(f => facilityIds.Contains(f.Id))
                .ToDictionaryAsync(f => f.Id, f => f.Name, cancellationToken)
                .ConfigureAwait(false);
            var zones = await TrayZonesAsync(dataSource, batches.Select(batch => batch.Id).ToArray(), cancellationToken).ConfigureAwait(false);
            foreach (var batch in batches)
            {
                var parts = new List<string>();
                if (facilities.TryGetValue(batch.FacilityId, out var facility))
                {
                    parts.Add(facility);
                }
                if (zones.TryGetValue(batch.Id, out var zone))
                {
                    parts.Add(zone);
                }
                if (parts.Count > 0)
                {
                    locations[batch.Id] = string.Join(" · ", parts);
                }
            }
        }

        var customers = new Dictionary<Guid, string>();
        if (layout.Fields.Contains("customer") && batches.Count > 0)
        {
            customers = await CustomersForHarvestDayAsync(db, batches, farm.TimeZone, cancellationToken).ConfigureAwait(false);
        }

        return batches.ToDictionary(batch => batch.Id, batch =>
        {
            var trays = batch.TrayCountStarted ?? batch.TrayCountPlanned;
            var qr = linkBase is null ? batch.BatchNumber : $"{linkBase}/b/{Uri.EscapeDataString(batch.BatchNumber)}";
            return (LabelFactory)((copy, total) =>
            {
                var lines = new List<string>();
                foreach (var field in layout.Fields)
                {
                    switch (field)
                    {
                        case "batch":
                            lines.Add(batch.BatchNumber);
                            break;
                        case "trays":
                            lines.Add(total == trays && trays > 1 ? $"Tray {copy} of {trays}" : trays == 1 ? "1 tray" : $"{trays} trays");
                            break;
                        case "sow":
                            lines.Add($"Sown {farm.Day(batch.ActualSowAt ?? batch.PlannedSowAt)}");
                            break;
                        case "harvest":
                            lines.Add($"Harvest {farm.Day(batch.ActualHarvestAt ?? batch.PlannedHarvestAt)}");
                            break;
                        case "customer" when customers.TryGetValue(batch.Id, out var customer):
                            lines.Add(customer);
                            break;
                        case "density" when batch.SeedDensityGrams > 0:
                            lines.Add($"{farm.Grams(batch.SeedDensityGrams)} seed / tray");
                            break;
                        case "seed_lot" when seedLots.TryGetValue(batch.Id, out var lots):
                            lines.Add($"Seed lot {lots}");
                            break;
                        case "location" when locations.TryGetValue(batch.Id, out var location):
                            lines.Add(location);
                            break;
                    }
                }

                return new LabelContent(batch.CropName, lines, qr);
            });
        });
    }

    /// <summary>
    /// Customers with an open order at this facility, for this crop, due on the batch's harvest day.
    /// Several names share one line. No matching order leaves the line off.
    /// </summary>
    private static async Task<Dictionary<Guid, string>> CustomersForHarvestDayAsync(
        MicroFarmDbContext db,
        List<BatchRecord> batches,
        string timeZone,
        CancellationToken cancellationToken)
    {
        var harvestDay = batches.ToDictionary(
            batch => batch.Id,
            batch => FarmClock.DateInZone(batch.ActualHarvestAt ?? batch.PlannedHarvestAt, timeZone));
        var cropIds = batches.Select(batch => batch.CropId).Distinct().ToList();
        if (cropIds.Count == 0)
        {
            return [];
        }

        var facilityIds = batches.Select(batch => batch.FacilityId).Distinct().ToList();
        var dates = harvestDay.Values.Distinct().ToList();
        var open = new[]
        {
            SalesOrderStatus.Confirmed,
            SalesOrderStatus.InPreparation,
            SalesOrderStatus.Packed,
            SalesOrderStatus.OutForDelivery,
        };
        var rows = await (
            from order in db.SalesOrders.AsNoTracking()
            join line in db.SalesOrderLines.AsNoTracking() on order.Id equals line.SalesOrderId
            join product in db.Products.AsNoTracking() on line.ProductId equals (Guid?)product.Id
            join customer in db.Customers.AsNoTracking() on order.CustomerId equals customer.Id
            where facilityIds.Contains(order.FacilityId)
                && open.Contains(order.Status)
                && product.CropId != null
                && cropIds.Contains(product.CropId.Value)
                && dates.Contains(order.TargetDeliveryDate)
            select new
            {
                order.FacilityId,
                order.TargetDeliveryDate,
                CropId = product.CropId!.Value,
                customer.Name,
            }).ToListAsync(cancellationToken).ConfigureAwait(false);

        var names = new Dictionary<Guid, string>();
        foreach (var batch in batches)
        {
            var day = harvestDay[batch.Id];
            var matched = rows
                .Where(row => row.FacilityId == batch.FacilityId && row.TargetDeliveryDate == day && row.CropId == batch.CropId && row.Name.Length > 0)
                .Select(row => row.Name)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (matched.Count > 0)
            {
                names[batch.Id] = string.Join(", ", matched);
            }
        }

        return names;
    }

    /// <summary>Grow zones each batch's trays sit on. Most trays are never shelved, so this is often empty.</summary>
    private static async Task<Dictionary<Guid, string>> TrayZonesAsync(NpgsqlDataSource dataSource, Guid[] batchIds, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select t.batch_id, string_agg(distinct z.name, ', ' order by z.name)
            from public.batch_trays t
            join public.shelves s on s.id = t.current_shelf_id and s.organization_id = t.organization_id
            join public.facility_zones z on z.id = s.zone_id and z.organization_id = s.organization_id
            where t.batch_id = any(@batch_ids)
            group by t.batch_id
            """;
        cmd.Parameters.AddWithValue("batch_ids", batchIds);
        var zones = new Dictionary<Guid, string>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            zones[reader.GetGuid(0)] = reader.GetString(1);
        }

        return zones;
    }

    private static async Task<Dictionary<Guid, LabelFactory>> PackLabelsAsync(
        MicroFarmDbContext db,
        FacilityAccessScope scope,
        List<Guid> ids,
        LabelLayout layout,
        FarmFormat farm,
        CancellationToken cancellationToken)
    {
        var stock = await db.PackagedStock.AsNoTracking()
            .Where(p => ids.Contains(p.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        stock = stock.Where(p => scope.Allows(p.FacilityId)).ToList();

        var productIds = stock.Select(p => p.ProductId).Distinct().ToList();
        var products = await db.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken)
            .ConfigureAwait(false);
        var harvestIds = stock.Where(p => p.PrimaryHarvestLogId != null).Select(p => p.PrimaryHarvestLogId!.Value).Distinct().ToList();
        var harvests = await db.HarvestLogs.AsNoTracking()
            .Where(h => harvestIds.Contains(h.Id))
            .ToDictionaryAsync(h => h.Id, h => h.HarvestLotNumber, cancellationToken)
            .ConfigureAwait(false);

        return stock.ToDictionary(item => item.Id, item =>
        {
            products.TryGetValue(item.ProductId, out var product);
            var lines = new List<string>();
            foreach (var field in layout.Fields)
            {
                switch (field)
                {
                    case "weight" when (item.ActualNetWeightGrams ?? product?.TargetNetWeightGrams) is { } grams && grams > 0:
                        lines.Add($"Net wt {farm.Grams(grams)}");
                        break;
                    case "lot":
                        lines.Add($"Lot {item.PackageLotNumber}");
                        break;
                    case "packed":
                        lines.Add($"Packed {farm.Day(item.PackDate)}");
                        break;
                    case "best_by" when item.BestByDate is { } bestBy:
                        lines.Add($"Best by {farm.Day(bestBy)}");
                        break;
                    case "harvest_lot" when item.PrimaryHarvestLogId is { } harvestId && harvests.TryGetValue(harvestId, out var harvestLot):
                        lines.Add($"Harvest lot {harvestLot}");
                        break;
                    case "farm":
                        // Only something made from a crop was grown.
                        lines.Add(product is { ProductType: ProductType.Other, CropId: null } ? $"Packed by {farm.Name}" : $"Grown by {farm.Name}");
                        break;
                }
            }

            // "Net wt 500 g" already says the size, so the title leaves it out.
            var title = product?.Name ?? "Product";
            var size = $", {ProductAmounts.WeightLabel(product?.TargetNetWeightGrams)}";
            if (layout.Fields.Contains("weight") && title.EndsWith(size, StringComparison.Ordinal))
            {
                title = title[..^size.Length];
            }

            var content = new LabelContent(title, lines, item.PackageLotNumber);
            return (LabelFactory)((_, _) => content);
        });
    }

    /// <summary>Where QR links point: Labels:LinkBaseUrl, else the first public web origin allowed by CORS.</summary>
    private static string? LinkBase(IConfiguration configuration)
    {
        var configured = configuration["Labels:LinkBaseUrl"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim().TrimEnd('/');
        }

        return CorsOrigins.Normalize(configuration.GetSection("Cors:AllowedOrigins").Get<string[]>())
            .FirstOrDefault(origin => origin.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                && !origin.Contains("localhost", StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<LabelSettings> LoadSettingsAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select settings::text from public.label_settings where organization_id = @org";
        cmd.Parameters.AddWithValue("org", organizationId);
        if (await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string json)
        {
            return LabelOptions.Defaults;
        }

        try
        {
            return LabelOptions.Sanitize(JsonSerializer.Deserialize<LabelSettingsInput>(json, StoredJson));
        }
        catch (JsonException)
        {
            return LabelOptions.Defaults;
        }
    }
}
