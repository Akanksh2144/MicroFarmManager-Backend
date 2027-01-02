using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Routing.Patterns;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

/// <summary>
/// The API signs in as mfm_api, which bypasses row-level security, so a forgotten
/// organization filter is the only thing between two farms. Every farm route is
/// called as farm B with farm A's record ids.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class CrossFarmRouteTests(ApiFactory factory)
{
    private static readonly Regex RouteParameter = new(@"\{(\*?)([^}:]+)(?::([^}]+))?\}", RegexOptions.Compiled);

    private static readonly string[] SkippedPrefixes =
    [
        "/health",
        "/openapi",
        "/mcp",
        "/api/v1/onboarding",
        "/api/v1/integrations/shopify/compliance",
        // Messaging tables land with the DB PR; seed + isolate once that migration is on main.
        "/api/v1/messaging",
        // Public branded catalog: anyone may read farm A's banners/plans by org id.
        "/api/v1/branded",
        // Shared prepaid catalog browse: ungated by design so Shiso can read it.
        "/api/v1/customer-subscriptions/catalog",
        // Owned by a person, not a farm. AppSubscriptionTests covers another person's id.
        "/api/v1/app/vacations",
    ];

    [IntegrationFact]
    public async Task FarmBCannotUseFarmARecordIds()
    {
        var mine = await factory.CreateFarmAsync("iso-a");
        var other = await factory.CreateFarmAsync("iso-b");
        foreach (var farm in new[] { mine, other })
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/pos", new { enabled = true }, HttpStatusCode.OK);
            await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/riders", new { enabled = true }, HttpStatusCode.OK);
        }

        var seeded = await SeedAsync(mine);
        var before = await FingerprintAsync(mine.OrganizationId);
        var failures = new List<string>();

        await AssertBodyCarriedIdsAsync(other, seeded, failures);

        foreach (var (method, pattern) in Routes())
        {
            var path = pattern.RawText ?? "";
            if (Skip(path))
            {
                continue;
            }

            if (!TryFill(path, seeded, out var url, out var unmapped))
            {
                failures.Add($"{method} {path} has no farm A id for {unmapped}");
                continue;
            }

            var carriesForeignId = seeded.Forbidden.Any(id => url.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
            using var response = await SendAsync(other, method, url, method == HttpMethod.Get ? null : new { });
            var status = response.StatusCode;

            if (method == HttpMethod.Get && carriesForeignId
                && status is not (HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
            {
                failures.Add($"GET {url} returned {(int)status}, expected a refusal");
                continue;
            }

            if (method != HttpMethod.Get && carriesForeignId && (int)status is < 400 or >= 500)
            {
                failures.Add($"{method} {url} returned {(int)status}; a write with farm A's id must be refused");
                continue;
            }

            if (method == HttpMethod.Get && !carriesForeignId)
            {
                var body = await response.Content.ReadAsStringAsync();
                var leaked = seeded.Forbidden.Where(id => body.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)).ToArray();
                if (leaked.Length > 0)
                {
                    failures.Add($"GET {url} included farm A's id {leaked[0]}");
                }
            }
        }

        var after = await FingerprintAsync(mine.OrganizationId);
        if (before != after)
        {
            failures.Add($"farm A's rows changed:{Environment.NewLine}{Diff(before, after)}");
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures.Take(80))
            + (failures.Count > 80 ? $"{Environment.NewLine}... and {failures.Count - 80} more" : ""));
    }

    private static async Task AssertBodyCarriedIdsAsync(TestFarm other, Seeded seeded, List<string> failures)
    {
        var cases = new (string Path, object Body)[]
        {
            ("/api/v1/orders", new
            {
                customerId = seeded.CustomerId,
                lines = new[] { new { productId = seeded.ProductId, quantityOrdered = 1, unitPrice = 10m, taxRatePercent = 0m } },
            }),
            ("/api/v1/batches", new
            {
                facilityId = other.RequireFacility(),
                cropId = seeded.CropId,
                trayCount = 1,
                targetHarvestAt = DateTimeOffset.UtcNow.AddDays(10),
            }),
            ("/api/v1/harvest/log", new { batchId = seeded.BatchId, traysHarvested = 1, grossYieldGrams = 100m }),
            ("/api/v1/packaged-stock", new
            {
                facilityId = other.RequireFacility(),
                productId = seeded.ProductId,
                primaryHarvestLogId = seeded.HarvestLogId,
                unitsPackaged = 1,
            }),
            ("/api/v1/inventory/adjust", new
            {
                consumableItemId = seeded.ConsumableItemId,
                quantityDelta = 1m,
                transactionType = "purchase_receipt",
                reason = "cross-farm",
            }),
        };

        foreach (var (path, body) in cases)
        {
            using var response = await SendAsync(other, HttpMethod.Post, path, body);
            if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
            {
                var text = await response.Content.ReadAsStringAsync();
                failures.Add($"POST {path} with farm A's id returned {(int)response.StatusCode}: {Trim(text)}");
            }
        }
    }

    private static async Task<Seeded> SeedAsync(TestFarm farm)
    {
        var cropId = await farm.CreateCropAsync();
        var productId = await farm.CreateProductAsync(cropId);
        var batchId = await farm.CreateGrowingBatchAsync(cropId, trayCount: 4);
        var harvestLogId = (await farm.Client.PostExpectingAsync("/api/v1/harvest/log", new
        {
            batchId,
            traysHarvested = 2,
            grossYieldGrams = 800m,
        }, HttpStatusCode.Created)).Id();
        var customerId = await farm.CreateCustomerAsync("Private Cafe");
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            lines = new[] { new { productId, quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created);
        var orderId = order.Id();
        var lineId = order.GetProperty("lines")[0].Id();
        var task = await farm.Client.PostExpectingAsync("/api/v1/tasks", new
        {
            facilityId = farm.RequireFacility(),
            batchId,
            title = "Water the rack",
            category = "watering",
            dueDate = DateOnly.FromDateTime(DateTime.UtcNow),
        }, HttpStatusCode.Created);
        var consumable = await farm.Client.PostExpectingAsync("/api/v1/inventory/consumables", new
        {
            name = "Coco coir",
            sku = $"coir-{Guid.NewGuid():N}"[..16],
            category = "substrate",
            baseUnit = "g",
        }, HttpStatusCode.Created);
        var stock = await farm.Client.PostExpectingAsync("/api/v1/packaged-stock", new
        {
            facilityId = farm.RequireFacility(),
            productId,
            primaryHarvestLogId = harvestLogId,
            unitsPackaged = 1,
        }, HttpStatusCode.Created);
        var zone = await farm.Client.PostExpectingAsync("/api/v1/facilities/zones", new
        {
            facilityId = farm.RequireFacility(),
            name = "Grow room",
            zoneType = "grow",
            environmentType = "indoor_controlled",
        }, HttpStatusCode.Created);
        var surplus = await farm.Client.PostExpectingAsync("/api/v1/surplus-lots", new
        {
            batchId,
            kind = "live_tray",
            quantity = 1m,
        }, HttpStatusCode.Created);
        var standing = await farm.Client.PostExpectingAsync("/api/v1/standing-orders", new
        {
            customerId,
            cadence = "weekly",
            deliveryDays = new[] { "Mon" },
            nextDeliveryDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(7)),
            lines = new[] { new { productId, description = "Sunflower", quantity = 1m, unit = "each", unitPrice = 100m } },
        }, HttpStatusCode.Created);
        var deliveryZone = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "Central",
            deliveryDays = new[] { 1 },
            cutoffDaysBefore = 1,
            cutoffTime = "18:00",
            minimumOrderAmount = 0m,
            deliveryFee = 0m,
        }, HttpStatusCode.Created);
        var group = await farm.Client.PostExpectingAsync("/api/v1/customer-groups", new
        {
            name = $"Brand {Guid.NewGuid():N}"[..20],
        }, HttpStatusCode.Created);
        var locationId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_locations where customer_id = @id order by is_primary desc limit 1", customerId);
        await farm.Client.PostExpectingAsync("/api/v1/storefront/categories", new
        {
            name = "Greens",
            publishShiso = true,
            publishBranded = false,
            productIds = new[] { productId },
        }, HttpStatusCode.OK);
        var categoryId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.storefront_categories where organization_id = @id order by created_at desc limit 1",
            farm.OrganizationId);
        await farm.Client.PostExpectingAsync("/api/v1/storefront/banners", new
        {
            storagePath = $"{farm.OrganizationId}/{Guid.NewGuid():D}.jpg",
            publicUrl = "https://example.com/banner.jpg",
            publishShiso = true,
            publishBranded = false,
            destination = "none",
        }, HttpStatusCode.NoContent);
        var bannerId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.storefront_banners where organization_id = @id order by created_at desc limit 1",
            farm.OrganizationId);
        await farm.Client.PostExpectingAsync("/api/v1/storefront/coupons", new
        {
            code = "GREENS10",
            percent = 10,
            publishShiso = true,
            publishBranded = false,
        }, HttpStatusCode.NoContent);
        var couponId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.storefront_coupons where organization_id = @id order by created_at desc limit 1",
            farm.OrganizationId);

        await IntegrationDatabase.ExecuteAsync(
            "update public.organizations set branded_app_status = 'active' where id = @id",
            ("id", farm.OrganizationId));
        await farm.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/storefront/subscription-settings", new
        {
            boxMode = "farm_mix",
            daysMode = "farm_fixed",
            deliveryWeekdays = new[] { 1 },
            varieties = Array.Empty<string>(),
        }, HttpStatusCode.OK);
        var subscriptionPlan = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-plans", new
        {
            name = "Cross-farm plan",
            boxSizeGrams = 100,
            deliveryCount = 4,
            price = 999,
            isVisible = true,
        }, HttpStatusCode.OK);
        var subscriptionPlanId = subscriptionPlan.Id();
        var subscriptionPurchase = await farm.Client.PostExpectingAsync("/api/v1/storefront/subscription-purchases", new
        {
            customerId,
            planId = subscriptionPlanId,
        }, HttpStatusCode.OK);
        var subscriptionPurchaseId = subscriptionPurchase.Id();

        await IntegrationDatabase.ExecuteAsync(
            """
            insert into public.customer_subscription_plans (organization_id, name, description, group_by, sort_order)
            select @id, 'Prepaid box', null, 'size', 0
            where not exists (
                select 1 from public.customer_subscription_plans where organization_id = @id
            )
            """,
            ("id", farm.OrganizationId));
        var catalogPlanId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_subscription_plans where organization_id = @id order by sort_order, created_at limit 1",
            farm.OrganizationId);
        var catalogSize = await farm.Client.PostExpectingAsync(
            $"/api/v1/customer-subscriptions/plans/{catalogPlanId}/sizes",
            new { name = "Single", boxSizeGrams = 100 },
            HttpStatusCode.OK);
        var catalogSizeId = catalogSize.Id();
        var catalogCard = await farm.Client.PostExpectingAsync(
            $"/api/v1/customer-subscriptions/plans/{catalogPlanId}/cards",
            new
            {
                name = "Single, 1 month",
                sizeId = catalogSizeId,
                deliveriesTotal = 4,
                priceTotal = 999,
            },
            HttpStatusCode.OK);
        var catalogCardId = catalogCard.Id();

        var productImport = await farm.Client.PostExpectingAsync(
            "/api/v1/product-imports", new { source = "spreadsheet", fileName = "products.xlsx" }, HttpStatusCode.Created);

        var productGroupId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select group_id from public.products where id = @id", productId);
        // A farm can't use the Stock pages, so its change comes from the database. StockTests has two brands try each other's.
        var restockOrderId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.restock_orders (organization_id, kind) values (@org_id, 'make') returning id", ("org_id", farm.OrganizationId));
        var supplierId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.suppliers (organization_id, name) values (@org_id, 'Sri Lakshmi Oils') returning id", ("org_id", farm.OrganizationId));
        var stockChangeId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.stock_changes (organization_id, kind) values (@org_id, 'counted') returning id",
            ("org_id", farm.OrganizationId));
        // Nothing is paid on this order, so its refund comes from the database too.
        var refundId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.order_refunds (organization_id, sales_order_id, amount, reduced_by) values (@org_id, @order_id, 10, 10) returning id",
            ("org_id", farm.OrganizationId), ("order_id", orderId));

        var noteId = (await farm.Client.PostExpectingAsync(
            $"/api/v1/customers/{customerId}/notes", new { body = "Private note" }, HttpStatusCode.Created)).GetProperty("noteId").GetGuid();
        var secondCustomerId = await farm.CreateCustomerAsync("Green Bowl Cafe 2");
        var savedGroup = await farm.Client.PostExpectingAsync(
            "/api/v1/customers/groups", new { name = "Regulars", filters = new { ordersFrom = 3 } }, HttpStatusCode.Created);
        var tagged = await farm.Client.PostExpectingAsync("/api/v1/customers/tags/changes", new
        {
            changes = new[] { new { name = "VIP", customerIds = new[] { customerId }, add = true } },
        }, HttpStatusCode.OK);
        var (messageId, offerId, testId) = await OfferAsync(farm, customerId);
        var customerImport = await farm.Client.PostExpectingAsync(
            "/api/v1/customers/imports", new { source = "spreadsheet", fileName = "customers.xlsx" }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync("/api/v1/pos-settings/counters", new { name = "Counter 1" }, HttpStatusCode.OK);
        var pos = await farm.Client.PostExpectingAsync("/api/v1/pos-settings/staff", new { name = "Asha", pin = "4826" }, HttpStatusCode.OK);

        var posDayId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.pos_days (organization_id, counter_id, opened_by, opening_cash) values (@org_id, @counter_id, @staff_id, 10) returning id",
            ("org_id", farm.OrganizationId), ("counter_id", pos.GetProperty("counters")[0].Id()), ("staff_id", pos.GetProperty("staff")[0].Id()));
        var posCashId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.pos_cash_entries (organization_id, day_id, staff_id, kind, amount, reason) values (@org_id, @day_id, @staff_id, 'in', 10, 'Change') returning id
            """, ("org_id", farm.OrganizationId), ("day_id", posDayId), ("staff_id", pos.GetProperty("staff")[0].Id()));
        var posQrId = await IntegrationDatabase.ScalarAsync<Guid>("""
            with device as (
                insert into public.pos_devices (organization_id, counter_id, token_hash) values (@org_id, @counter_id, encode(sha256(@counter_id::text::bytea), 'hex')) returning id
            )
            insert into public.pos_upi_qrs (id, organization_id, counter_id, device_id, sale_id, external_id, gateway_live, amount, content, expires_at)
            select gen_random_uuid(), @org_id, @counter_id, id, gen_random_uuid(), 'qr_' || id, false, 10, 'upi://pay', now() + interval '20 minutes' from device returning id
            """, ("org_id", farm.OrganizationId), ("counter_id", pos.GetProperty("counters")[0].Id()));

        // TeamRolesTests has two brands try each other's roles with a real change.
        var role = await farm.Client.PostExpectingAsync("/api/v1/organization/roles", new { name = "Evening shift", areas = new { orders = "view" } }, HttpStatusCode.Created);

        var ids = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase)
        {
            ["cropId"] = cropId,
            ["productId"] = productId,
            ["batchId"] = batchId,
            ["harvestLogId"] = harvestLogId,
            ["primaryHarvestLogId"] = harvestLogId,
            ["customerId"] = customerId,
            ["orderId"] = orderId,
            ["salesOrderId"] = orderId,
            ["lineId"] = lineId,
            ["salesOrderLineId"] = lineId,
            ["orderLineId"] = lineId,
            ["taskId"] = task.Id(),
            ["facilityId"] = farm.RequireFacility(),
            ["consumableItemId"] = consumable.Id(),
            ["itemId"] = consumable.Id(),
            ["packagedStockId"] = stock.Id(),
            ["stockId"] = stock.Id(),
            ["zoneId"] = zone.Id(),
            ["surplusLotId"] = surplus.Id(),
            ["standingOrderId"] = standing.Id(),
            ["deliveryZoneId"] = deliveryZone.Id(),
            ["locationId"] = locationId,
            ["customerLocationId"] = locationId,
            ["groupId"] = group.Id(),
            ["customerGroupId"] = group.Id(),
            ["linkId"] = stock.Id(),
            ["membershipId"] = farm.MembershipId,
            ["userId"] = farm.UserId,
            ["organizationId"] = farm.OrganizationId,
            ["orgId"] = farm.OrganizationId,
            ["planId"] = catalogPlanId,
            ["purchaseId"] = subscriptionPurchaseId,
            ["sizeId"] = catalogSizeId,
            ["cardId"] = catalogCardId,
            ["refundId"] = refundId,
            ["noteId"] = noteId,
            ["otherId"] = secondCustomerId,
            ["savedGroupId"] = savedGroup.Id(),
            ["tagId"] = tagged.GetProperty("undo")[0].GetProperty("tagId").GetGuid(),
            ["roleId"] = role.Id(),
            ["messageId"] = messageId,
            ["offerId"] = offerId,
            ["testId"] = testId,
        };

        var segments = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase)
        {
            ["crops"] = cropId,
            ["crop"] = cropId,
            ["products"] = productId,
            ["product"] = productId,
            ["product-groups"] = productGroupId,
            ["product-imports"] = productImport.Id(),
            ["imports"] = customerImport.Id(),
            ["batches"] = batchId,
            ["batch"] = batchId,
            ["logs"] = harvestLogId,
            ["harvest"] = harvestLogId,
            ["customers"] = customerId,
            ["customer"] = customerId,
            ["orders"] = orderId,
            ["order"] = orderId,
            ["lines"] = lineId,
            ["tasks"] = task.Id(),
            ["task"] = task.Id(),
            ["facilities"] = farm.RequireFacility(),
            ["facility"] = farm.RequireFacility(),
            ["consumables"] = consumable.Id(),
            ["items"] = consumable.Id(),
            ["packaged-stock"] = stock.Id(),
            ["zones"] = zone.Id(),
            ["surplus-lots"] = surplus.Id(),
            ["standing-orders"] = standing.Id(),
            ["deliveries"] = orderId,
            ["riders"] = farm.UserId,
            ["delivery-zones"] = deliveryZone.Id(),
            ["delivery-areas"] = deliveryZone.Id(),
            ["locations"] = locationId,
            ["customer-groups"] = group.Id(),
            ["members"] = farm.MembershipId,
            ["memberships"] = farm.MembershipId,
            ["team"] = farm.MembershipId,
            ["users"] = farm.UserId,
            ["organizations"] = farm.OrganizationId,
            ["banners"] = bannerId,
            ["categories"] = categoryId,
            ["coupons"] = couponId,
            ["subscription-plans"] = subscriptionPlanId,
            ["subscription-purchases"] = subscriptionPurchaseId,
            ["subscriptions"] = subscriptionPurchaseId,
            ["sizes"] = catalogSizeId,
            ["cards"] = catalogCardId,
            ["changes"] = stockChangeId,
            ["restock-orders"] = restockOrderId,
            ["suppliers"] = supplierId,
            ["plans"] = catalogPlanId,
            ["counters"] = pos.GetProperty("counters")[0].Id(),
            ["staff"] = pos.GetProperty("staff")[0].Id(),
            ["pos-days"] = posDayId,
            ["upi-qrs"] = posQrId,
            ["days"] = posDayId,
            ["cash"] = posCashId,
            ["roles"] = role.Id(),
            ["bills"] = orderId,
        };

        var forbidden = ids.Values.Append(farm.OrganizationId).Append(farm.UserId).Append(farm.MembershipId).Distinct().ToArray();
        return new Seeded(ids, segments, forbidden, customerId, productId, cropId, batchId, harvestLogId, consumable.Id());
    }

    private IEnumerable<(HttpMethod Method, RoutePattern Pattern)> Routes()
    {
        foreach (var source in factory.Services.GetServices<EndpointDataSource>())
        {
            foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
            {
                var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods;
                if (methods is null)
                {
                    continue;
                }

                foreach (var name in methods)
                {
                    if (name is "GET" or "POST" or "PUT" or "PATCH" or "DELETE")
                    {
                        yield return (new HttpMethod(name), endpoint.RoutePattern);
                    }
                }
            }
        }
    }

    private static bool Skip(string path)
    {
        if (SkippedPrefixes.Any(prefix => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return path.Contains("/webhooks", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/stream", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryFill(string pattern, Seeded seeded, out string url, out string unmapped)
    {
        unmapped = "";
        var failed = false;
        var missing = "";
        url = RouteParameter.Replace(pattern, match =>
        {
            var name = match.Groups[2].Value;
            var constraint = match.Groups[3].Value;
            if (match.Groups[1].Value == "*" || !IsGuidParameter(name, constraint))
            {
                return "x";
            }

            if (seeded.ByName.TryGetValue(name, out var named))
            {
                return named.ToString();
            }

            var prefix = pattern[..match.Index].TrimEnd('/');
            var slash = prefix.LastIndexOf('/');
            var segment = slash < 0 ? prefix : prefix[(slash + 1)..];
            if (seeded.BySegment.TryGetValue(segment, out var fromSegment))
            {
                return fromSegment.ToString();
            }

            if (StandIn(pattern))
            {
                return seeded.CustomerId.ToString();
            }

            failed = true;
            missing = string.IsNullOrEmpty(missing) ? name : $"{missing}, {name}";
            return Guid.Empty.ToString();
        });
        unmapped = missing;
        return !failed;
    }

    private static readonly string[] StandInPrefixes =
    [
        "/api/v1/integrations/",
        "/api/v1/admin/",
        "/api/v1/me/",
        "/api/v1/notifications",
        "/api/v1/mcp-tokens",
    ];

    private static bool StandIn(string pattern) =>
        StandInPrefixes.Any(prefix => pattern.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsGuidParameter(string name, string constraint) =>
        constraint.Contains("guid", StringComparison.OrdinalIgnoreCase)
        || constraint.Length == 0 && (name.Equals("id", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Id", StringComparison.Ordinal));

    /// <summary>A message and an offer that was sent with it, and a test.</summary>
    private static async Task<(Guid MessageId, Guid OfferId, Guid TestId)> OfferAsync(TestFarm farm, Guid customerId)
    {
        var messageId = await IntegrationDatabase.ScalarAsync<Guid>("""
            insert into public.whatsapp_templates (organization_id, meta_template_id, name, language, category, status, components_json, written_at)
            values (@org_id, 'm1', 'offer_20270102_0a1b2c3d', 'en', 'MARKETING', 'approved', '{"components":[{"type":"BODY","text":"Hello"}]}', now())
            returning id
            """, ("org_id", farm.OrganizationId));
        var offerId = await IntegrationDatabase.ScalarAsync<Guid>("""
            with offer as (
                insert into public.messaging_campaigns
                    (organization_id, name, channel_mode, reaches, audience_name, template_id, message_text, status, started_at, total_recipients, sent_count)
                values (@org_id, 'All', 'whatsapp', 'customers', 'All', @message_id, 'Hello', 'sent', now(), 1, 1) returning id
            )
            insert into public.messaging_campaign_recipients (campaign_id, organization_id, customer_id, channel, resolved_address, state)
            select id, @org_id, @customer_id, 'whatsapp', '+919812345678', 'sent' from offer returning campaign_id
            """, ("org_id", farm.OrganizationId), ("message_id", messageId), ("customer_id", customerId));
        return (messageId, offerId, await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.messaging_send_audit (organization_id, channel, outcome) values (@org_id, 'whatsapp', 'sent') returning id",
            ("org_id", farm.OrganizationId)));
    }

    private static async Task<HttpResponseMessage> SendAsync(TestFarm farm, HttpMethod method, string url, object? body)
    {
        for (var attempt = 0; attempt < 6; attempt++)
        {
            using var request = new HttpRequestMessage(method, url)
            {
                Content = body is null ? null : JsonContent.Create(body),
            };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var response = await farm.Client.SendAsync(request, timeout.Token);
            if (response.StatusCode != HttpStatusCode.TooManyRequests)
            {
                return response;
            }

            var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
            response.Dispose();
            await Task.Delay(wait > TimeSpan.FromSeconds(15) ? TimeSpan.FromSeconds(15) : wait);
        }

        throw new InvalidOperationException($"{method} {url} stayed rate limited.");
    }

    private static async Task<string> FingerprintAsync(Guid organizationId)
    {
        await using var connection = await IntegrationDatabase.OpenAsync();
        var tables = new List<string>();
        await using (var list = connection.CreateCommand())
        {
            list.CommandText = """
                select c.table_name
                from information_schema.columns c
                join information_schema.tables t
                  on t.table_schema = c.table_schema and t.table_name = c.table_name
                where c.table_schema = 'public'
                  and c.column_name = 'organization_id'
                  and t.table_type = 'BASE TABLE'
                order by c.table_name;
                """;
            await using var reader = await list.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var name = reader.GetString(0);
                if (Regex.IsMatch(name, "^[a-z0-9_]+$"))
                {
                    tables.Add(name);
                }
            }
        }

        var parts = string.Join(" union all ", tables.Select(table =>
            $"select '{table}:' || count(*)::text as line from public.{table} where organization_id = @id"));
        await using var command = connection.CreateCommand();
        command.CommandText = $"select string_agg(line, ',' order by line) from ({parts}) as counts";
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, organizationId);
        return (string?)await command.ExecuteScalarAsync() ?? "";
    }

    private static string Diff(string before, string after)
    {
        var left = before.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var right = after.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var changed = left.Except(right).Concat(right.Except(left)).Order();
        return string.Join(Environment.NewLine, changed);
    }

    private static string Trim(string text) => text.Length <= 240 ? text : text[..240];

    private sealed record Seeded(
        Dictionary<string, Guid> ByName,
        Dictionary<string, Guid> BySegment,
        Guid[] Forbidden,
        Guid CustomerId,
        Guid ProductId,
        Guid CropId,
        Guid BatchId,
        Guid HarvestLogId,
        Guid ConsumableItemId);
}
