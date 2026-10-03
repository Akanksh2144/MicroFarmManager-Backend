using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class ChainOutletIntegrationTests(ApiFactory factory)
{
    [IntegrationFact]
    public async Task FarmApprovesEachOutletAndNewOutletsInsideAnAreaJoinOnTheirOwn()
    {
        var farm = await factory.CreateFarmAsync("chain-approve");
        var zone = await CreateZoneAsync(farm, "West Hyderabad", "500034", "500 081");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var (buyer, _) = await CreateBuyerAsync("chain");
        using var _buyer = buyer;

        var business = await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "Third Wave",
            businessType = "Café",
            yourName = "Asha Rao",
            locations = new[]
            {
                Outlet("Banjara Hills", "500034"),
                Outlet("Hitech City", "500081"),
                Outlet("Indiranagar", "560038"),
            },
        }, HttpStatusCode.Created);
        var outlets = business.GetProperty("locations").EnumerateArray().ToDictionary(l => l.Text("name"), l => l.Id());

        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        var request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
        var rows = request.GetProperty("outlets").EnumerateArray().ToDictionary(o => o.Text("name"));
        Assert.Equal(3, rows.Count);
        Assert.Equal(zone, rows["Banjara Hills"].GetProperty("zoneId").GetGuid());
        Assert.Equal(JsonValueKind.Null, rows["Indiranagar"].GetProperty("zoneId").ValueKind);

        var approved = await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new
        {
            locations = new object[]
            {
                new { id = rows["Banjara Hills"].Id(), approve = true },
                new { id = rows["Hitech City"].Id(), approve = true },
                new { id = rows["Indiranagar"].Id(), approve = false, reason = "We do not deliver to Bengaluru yet." },
            },
        }, HttpStatusCode.OK);
        var customerId = approved.GetProperty("customerId").GetGuid();

        var locations = (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations")).EnumerateArray().ToList();
        Assert.Equal(2, locations.Count(l => l.Text("status") == "active"));
        Assert.All(locations.Where(l => l.Text("status") == "active"), l => Assert.Equal(zone, l.GetProperty("deliveryZoneId").GetGuid()));

        var mine = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray());
        Assert.Equal("approved", mine.Text("status"));
        var mineOutlets = mine.GetProperty("outlets").EnumerateArray().ToDictionary(o => o.Text("name"));
        Assert.Equal("declined", mineOutlets["Indiranagar"].Text("decision"));
        Assert.Equal("We do not deliver to Bengaluru yet.", mineOutlets["Indiranagar"].Text("declineReason"));
        var terms = mineOutlets["Banjara Hills"].GetProperty("terms");
        Assert.Equal("West Hyderabad", terms.Text("areaName"));
        Assert.Equal("18:00", terms.Text("cutoffTime"));

        var gachibowli = (await buyer.PostExpectingAsync("/api/v1/buyer/business/locations", Outlet("Gachibowli", "500 081"), HttpStatusCode.Created)).Id();
        var kokapet = (await buyer.PostExpectingAsync("/api/v1/buyer/business/locations", Outlet("Kokapet", "500075"), HttpStatusCode.Created)).Id();
        await buyer.PostExpectingAsync($"/api/v1/buyer/connections/{sent.Id()}/locations", new { locationIds = new[] { gachibowli, kokapet } }, HttpStatusCode.OK);

        mine = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/connections")).EnumerateArray());
        mineOutlets = mine.GetProperty("outlets").EnumerateArray().ToDictionary(o => o.Text("name"));
        Assert.Equal("approved", mineOutlets["Gachibowli"].Text("decision"));
        Assert.Equal("pending", mineOutlets["Kokapet"].Text("decision"));
        Assert.True(mineOutlets["Kokapet"].GetProperty("outsideArea").GetBoolean());

        var waiting = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
        Assert.Equal("Kokapet", Assert.Single(waiting.GetProperty("outlets").EnumerateArray(), o => o.Text("decision") == "pending").Text("name"));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>("""
            select count(*) from public.system_alerts
            where entity_type = 'buyer_connection_request' and entity_id = @id and not is_dismissed
            """, sent.Id()));
        Assert.True(outlets.ContainsKey("Hitech City"));
    }

    [IntegrationFact]
    public async Task MovingOutOfEveryAreaSendsTheOutletBackForApproval()
    {
        var farm = await factory.CreateFarmAsync("chain-move");
        await CreateZoneAsync(farm, "Central", "500034");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "move", ("Banjara Hills", "500034"));
        using var _buyer = buyer;
        var locationId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.buyer_locations where business_id = @id", businessId);

        await buyer.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/buyer/business/locations/{locationId}", new { postalCode = "600001" }, HttpStatusCode.OK);
        Assert.Equal("pending", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.customer_locations where buyer_location_id = @id and status <> 'archived'", locationId));
        var waiting = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
        Assert.Equal("pending", Assert.Single(waiting.GetProperty("outlets").EnumerateArray()).Text("decision"));

        await buyer.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/buyer/business/locations/{locationId}", new { postalCode = "500034" }, HttpStatusCode.OK);
        var customerLocation = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_locations where buyer_location_id = @id and status <> 'archived'", locationId);
        var customerId = await IntegrationDatabase.ScalarAsync<Guid>("select customer_id from public.customer_locations where id = @id", customerLocation);
        await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations/{customerLocation}/approve", new { }, HttpStatusCode.OK);
        Assert.Empty((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
    }

    [IntegrationFact]
    public async Task OutletManagersChooseFarmsOnlyWhenTheChainAllowsIt()
    {
        var farm = await factory.CreateFarmAsync("chain-roles");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var (admin, _) = await CreateBuyerAsync("admin");
        using var _admin = admin;
        var business = await admin.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "Chai Point",
            locations = new[] { Outlet("Koramangala", "560034"), Outlet("HSR Layout", "560102") },
        }, HttpStatusCode.Created);
        var outlets = business.GetProperty("locations").EnumerateArray().ToDictionary(l => l.Text("name"), l => l.Id());

        var managerEmail = $"manager-{Guid.NewGuid().ToString("N")[..10]}@integration.test";
        await admin.PostExpectingAsync("/api/v1/buyer/business/members", new
        {
            email = managerEmail,
            name = "Ravi",
            role = "outlet_manager",
            locationIds = new[] { outlets["Koramangala"] },
        }, HttpStatusCode.OK);
        var managerId = await IntegrationDatabase.CreateAuthUserAsync(managerEmail);
        using var manager = factory.CreateClient(TestTokens.Issue(managerId, managerEmail));

        var joined = await manager.GetExpectingOkAsync("/api/v1/buyer/business");
        Assert.Equal("outlet_manager", joined.GetProperty("me").Text("role"));
        await manager.PostExpectingAsync("/api/v1/buyer/connections", new { code, locationIds = new[] { outlets["Koramangala"] } }, HttpStatusCode.Forbidden);
        await manager.SendExpectingAsync(HttpMethod.Patch, "/api/v1/buyer/business", new { supplierChoice = "outlets" }, HttpStatusCode.Forbidden);

        await admin.SendExpectingAsync(HttpMethod.Patch, "/api/v1/buyer/business", new { supplierChoice = "outlets" }, HttpStatusCode.OK);
        await manager.PostExpectingAsync("/api/v1/buyer/connections", new { code, locationIds = new[] { outlets["HSR Layout"] } }, HttpStatusCode.Forbidden);
        var sent = await manager.PostExpectingAsync("/api/v1/buyer/connections", new { code, locationIds = new[] { outlets["Koramangala"] } }, HttpStatusCode.Created);

        var request = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray());
        Assert.Equal(sent.Id(), request.Id());
        Assert.Equal("Koramangala", Assert.Single(request.GetProperty("outlets").EnumerateArray()).Text("name"));
    }

    [IntegrationFact]
    public async Task InvitesJoinOnTheConfirmedSignInEmailNotTheTokenClaim()
    {
        var (admin, _) = await CreateBuyerAsync("invite-admin");
        using var _admin = admin;
        await admin.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "Invite check",
            locations = new[] { Outlet("Kondapur", "500084") },
        }, HttpStatusCode.Created);
        var invitedEmail = $"invitee-{Guid.NewGuid().ToString("N")[..10]}@integration.test";
        await admin.PostExpectingAsync("/api/v1/buyer/business/members", new { email = invitedEmail, name = "Meera", role = "accounts" }, HttpStatusCode.OK);

        var impostorId = await IntegrationDatabase.CreateAuthUserAsync($"impostor-{Guid.NewGuid().ToString("N")[..10]}@integration.test");
        using (var impostor = factory.CreateClient(TestTokens.Issue(impostorId, invitedEmail)))
        {
            await impostor.SendExpectingAsync(HttpMethod.Get, "/api/v1/buyer/business", null, HttpStatusCode.NotFound);
        }

        var inviteeId = await IntegrationDatabase.CreateAuthUserAsync(invitedEmail);
        await IntegrationDatabase.ExecuteAsync("update auth.users set email_confirmed_at = null where id = @id", ("id", inviteeId));
        using var invitee = factory.CreateClient(TestTokens.Issue(inviteeId, invitedEmail));
        await invitee.SendExpectingAsync(HttpMethod.Get, "/api/v1/buyer/business", null, HttpStatusCode.NotFound);

        await IntegrationDatabase.ExecuteAsync("update auth.users set email_confirmed_at = now() where id = @id", ("id", inviteeId));
        var joined = await invitee.GetExpectingOkAsync("/api/v1/buyer/business");
        Assert.Equal("accounts", joined.GetProperty("me").Text("role"));
    }

    [IntegrationFact]
    public async Task OrdersUseTheOutletAddressTermsAndWarnings()
    {
        var farm = await factory.CreateFarmAsync("chain-orders");
        var zone = await CreateZoneAsync(farm, "Central", "500034");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "orders", ("Banjara Hills", "500034"), ("Jubilee Hills", "500034"));
        using var _buyer = buyer;
        var customerId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.buyer_connection_requests where buyer_business_id = @id", businessId);
        var jubilee = (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations"))
            .EnumerateArray().Single(l => l.Text("name") == "Jubilee Hills").Id();

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/locations/{jubilee}", new
        {
            creditLimit = 100m,
            standardDiscountPercent = 10m,
        }, HttpStatusCode.OK);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/account", new { billingMode = "per_location" }, HttpStatusCode.OK);

        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);
        var tuesday = NextDay(DayOfWeek.Tuesday);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId,
            customerLocationId = jubilee,
            status = "confirmed",
            targetDeliveryDate = tuesday.ToString("yyyy-MM-dd"),
            lines = new[] { new { productId, quantityOrdered = 2, unitPrice = 150m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created);

        Assert.Equal(jubilee, order.GetProperty("customerLocationId").GetGuid());
        Assert.Equal("500034", order.Text("deliveryPostalCode"));
        Assert.Equal("Jubilee Hills road", order.Text("deliveryAddressLine1"));
        Assert.Equal(270m, order.GetProperty("totalAmount").GetDecimal());
        var warnings = order.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()!).ToList();
        Assert.Contains(warnings, w => w.Contains("not Tuesday"));
        Assert.Contains(warnings, w => w.Contains("credit limit"));

        var statement = await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/statement");
        Assert.Equal("per_location", statement.Text("billingMode"));
        var jubileeLine = statement.GetProperty("outlets").EnumerateArray().Single(o => o.GetProperty("locationId").GetGuid() == jubilee);
        Assert.Equal(270m, jubileeLine.GetProperty("outstanding").GetDecimal());
        Assert.Equal(zone, (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations"))
            .EnumerateArray().Single(l => l.Id() == jubilee).GetProperty("deliveryZoneId").GetGuid());
    }

    [IntegrationFact]
    public async Task APincodeBelongsToOneAreaAndRemovingItFlagsOutlets()
    {
        var farm = await factory.CreateFarmAsync("chain-zones");
        var central = await CreateZoneAsync(farm, "Central", "500034", "500033");
        var clash = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West",
            deliveryDays = new[] { 2 },
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.BadRequest);
        Assert.Contains("Central", clash.GetRawText());

        var match = await farm.Client.GetExpectingOkAsync("/api/v1/delivery-zones/match?postalCode=500%20033");
        Assert.Equal(central, match.GetProperty("zoneId").GetGuid());

        var (buyer, businessId) = await ConnectedChainAsync(farm, "zones", ("Banjara Hills", "500034"));
        using var _buyer = buyer;
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/delivery-zones/{central}", new { postalCodes = new[] { "500033" } }, HttpStatusCode.OK);

        var zone = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/delivery-zones")).EnumerateArray());
        Assert.Equal(1, zone.GetProperty("outletsOutsideArea").GetInt64());
        var customerId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.buyer_connection_requests where buyer_business_id = @id", businessId);
        var outlet = Assert.Single((await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations")).EnumerateArray());
        Assert.Equal("active", outlet.Text("status"));
        Assert.True(outlet.GetProperty("outsideArea").GetBoolean());
    }

    [IntegrationFact]
    public async Task BuyerAsksForCreditFarmOffersAndAcceptingPutsTheCustomerOnNetTerms()
    {
        var farm = await factory.CreateFarmAsync("credit-central");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "credit", ("Banjara Hills", "500034"), ("Jubilee Hills", "500033"));
        using var _buyer = buyer;
        var outlets = await IntegrationDatabase.ScalarAsync<Guid[]>(
            "select array_agg(id order by name) from public.buyer_locations where business_id = @id", businessId);
        var (banjara, jubilee) = (outlets[0], outlets[1]);
        var ask = new { farmId = farm.OrganizationId, locationId = banjara, netDays = 15, note = "We order twice a week." };

        var asked = await buyer.PostExpectingAsync("/api/v1/buyer/credit-requests", ask, HttpStatusCode.OK);
        Assert.Equal(("requested", "customer"), (asked.Text("status"), asked.Text("scope")));
        await buyer.SendExpectingAsync(HttpMethod.Post, "/api/v1/buyer/credit-requests", ask with { locationId = jubilee }, HttpStatusCode.Conflict);

        var waiting = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/credit-requests")).EnumerateArray());
        Assert.Equal(15, waiting.GetProperty("requestedDays").GetInt32());
        Assert.Equal("We order twice a week.", waiting.Text("note"));
        Assert.Equal("Banjara Hills", waiting.Text("outletName"));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.system_alerts where entity_id = @id and alert_type = 'buyer_credit_request' and not is_dismissed", asked.Id()));

        await buyer.SendExpectingAsync(HttpMethod.Post, $"/api/v1/buyer/credit-requests/{asked.Id()}/accept", new { }, HttpStatusCode.Conflict);
        await farm.Client.PostExpectingAsync($"/api/v1/credit-requests/{asked.Id()}/offer", new { netDays = 30, creditLimit = 20000m }, HttpStatusCode.OK);
        var offered = Assert.Single((await buyer.GetExpectingOkAsync("/api/v1/buyer/credit-requests")).EnumerateArray());
        Assert.Equal(("offered", 30, 20000m), (offered.Text("status"), offered.GetProperty("offeredDays").GetInt32(), offered.GetProperty("offeredLimit").GetDecimal()));

        await buyer.PostExpectingAsync($"/api/v1/buyer/credit-requests/{asked.Id()}/accept", new { }, HttpStatusCode.OK);
        Assert.Equal("net/30/20000.00", await IntegrationDatabase.ScalarAsync<string>(
            "select c.payment_terms::text || '/' || c.payment_terms_days || '/' || c.credit_limit from public.customers c join public.buyer_connection_requests r on r.customer_id = c.id where r.buyer_business_id = @id",
            businessId));
        var payment = (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{farm.OrganizationId}/catalog?locationId={jubilee}")).GetProperty("payment");
        Assert.Equal(("credit", 30), (payment.Text("mode"), payment.GetProperty("netDays").GetInt32()));
        Assert.Empty((await farm.Client.GetExpectingOkAsync("/api/v1/credit-requests")).EnumerateArray());
        await buyer.SendExpectingAsync(HttpMethod.Post, "/api/v1/buyer/credit-requests", ask, HttpStatusCode.Conflict);
    }

    [IntegrationFact]
    public async Task OutletsBilledOnTheirOwnAskForCreditSeparately()
    {
        var farm = await factory.CreateFarmAsync("credit-outlets");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "credit-own", ("Banjara Hills", "500034"), ("Jubilee Hills", "500033"));
        using var _buyer = buyer;
        var customerId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.buyer_connection_requests where buyer_business_id = @id", businessId);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/account", new { billingMode = "per_location" }, HttpStatusCode.OK);
        var outlets = await IntegrationDatabase.ScalarAsync<Guid[]>(
            "select array_agg(id order by name) from public.buyer_locations where business_id = @id", businessId);
        var (banjara, jubilee) = (outlets[0], outlets[1]);

        var first = await buyer.PostExpectingAsync("/api/v1/buyer/credit-requests", new { farmId = farm.OrganizationId, locationId = banjara, netDays = 7 }, HttpStatusCode.OK);
        var second = await buyer.PostExpectingAsync("/api/v1/buyer/credit-requests", new { farmId = farm.OrganizationId, locationId = jubilee, netDays = 15 }, HttpStatusCode.OK);
        Assert.Equal("outlet", first.Text("scope"));

        await farm.Client.PostExpectingAsync($"/api/v1/credit-requests/{first.Id()}/decline", new { reason = "Order a few more weeks first." }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync($"/api/v1/credit-requests/{second.Id()}/offer", new { netDays = 15, creditLimit = 5000m }, HttpStatusCode.OK);
        await buyer.PostExpectingAsync($"/api/v1/buyer/credit-requests/{second.Id()}/accept", new { }, HttpStatusCode.OK);

        var mine = (await buyer.GetExpectingOkAsync("/api/v1/buyer/credit-requests")).EnumerateArray().ToDictionary(r => r.GetProperty("locationId").GetGuid());
        Assert.Equal(("declined", "Order a few more weeks first."), (mine[banjara].Text("status"), mine[banjara].Text("declineReason")));
        Assert.Equal("accepted", mine[jubilee].Text("status"));
        Assert.Equal("due_on_receipt", await IntegrationDatabase.ScalarAsync<string>("select payment_terms::text from public.customers where id = @id", customerId));
        Assert.Equal("credit", (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{farm.OrganizationId}/catalog?locationId={jubilee}")).GetProperty("payment").Text("mode"));
        Assert.Equal("on_delivery", (await buyer.GetExpectingOkAsync($"/api/v1/buyer/farms/{farm.OrganizationId}/catalog?locationId={banjara}")).GetProperty("payment").Text("mode"));

        var again = await buyer.PostExpectingAsync("/api/v1/buyer/credit-requests", new { farmId = farm.OrganizationId, locationId = banjara, netDays = 7 }, HttpStatusCode.OK);
        var withdrawn = await buyer.PostExpectingAsync($"/api/v1/buyer/credit-requests/{again.Id()}/turn-down", new { }, HttpStatusCode.OK);
        Assert.Equal("withdrawn", withdrawn.Text("status"));
    }

    [IntegrationFact]
    public async Task AcceptingCreditNeverWritesToAnotherFarmsOutlet()
    {
        var farm = await factory.CreateFarmAsync("credit-tenant");
        var other = await factory.CreateFarmAsync("credit-tenant-other");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "credit-tenant", ("Banjara Hills", "500034"));
        using var _buyer = buyer;
        var customerId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.buyer_connection_requests where buyer_business_id = @id", businessId);
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/account", new { billingMode = "per_location" }, HttpStatusCode.OK);
        var banjara = await IntegrationDatabase.ScalarAsync<Guid>("select id from public.buyer_locations where business_id = @id", businessId);
        var asked = await buyer.PostExpectingAsync("/api/v1/buyer/credit-requests", new { farmId = farm.OrganizationId, locationId = banjara, netDays = 15 }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync($"/api/v1/credit-requests/{asked.Id()}/offer", new { netDays = 30, creditLimit = 9000m }, HttpStatusCode.OK);

        var otherCustomer = await other.CreateCustomerAsync("Someone else's cafe");
        var otherOutlet = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.customer_locations where customer_id = @id order by is_primary desc limit 1", otherCustomer);
        // The tenant foreign key now refuses this row, so it is planted with FK triggers off to prove the code check too.
        await IntegrationDatabase.ExecuteAsync("""
            begin;
            set local session_replication_role = replica;
            update public.buyer_credit_requests set customer_location_id = @outlet where id = @id;
            commit;
            """,
            ("outlet", otherOutlet),
            ("id", asked.Id()));

        await buyer.SendExpectingAsync(HttpMethod.Post, $"/api/v1/buyer/credit-requests/{asked.Id()}/accept", new { }, HttpStatusCode.NotFound);

        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select credit_limit is null and payment_terms_days is null from public.customer_locations where id = @id", otherOutlet));
        Assert.Equal("offered", await IntegrationDatabase.ScalarAsync<string>(
            "select status from public.buyer_credit_requests where id = @id", asked.Id()));
    }

    [IntegrationFact]
    public async Task OptionalOutletFieldsCanBeCleared()
    {
        var farm = await factory.CreateFarmAsync("outlet-clear");
        var customerId = await farm.CreateCustomerAsync("Third Wave Kondapur");
        var outlet = await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations", Outlet("Kondapur", "500084"), HttpStatusCode.Created);
        var path = $"/api/v1/customers/{customerId}/locations/{outlet.Id()}";
        await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { addressLine2 = "Floor 2", instructions = "Back door" }, HttpStatusCode.OK);

        var cleared = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { addressLine2 = "", instructions = "  " }, HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("addressLine2").ValueKind);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("instructions").ValueKind);
        Assert.Equal("Asha Rao", cleared.Text("contactName"));

        await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { addressLine2 = "Floor 3" }, HttpStatusCode.OK);
        var renamed = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { name = "Kondapur X" }, HttpStatusCode.OK);
        Assert.Equal("Kondapur X", renamed.Text("name"));
        Assert.Equal("Floor 3", renamed.Text("addressLine2"));
        Assert.Equal("Asha Rao", renamed.Text("contactName"));
        Assert.Equal("+91 98480 11223", renamed.Text("phone"));
    }

    [IntegrationFact]
    public async Task BuyersWithdrawOutletsCloseOutletsAndRemovePeople()
    {
        var farm = await factory.CreateFarmAsync("buyer-writes");
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var (buyer, _) = await CreateBuyerAsync("writes");
        using var _buyer = buyer;
        var business = await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "Chain writes",
            locations = new[] { Outlet("Kondapur", "500084"), Outlet("Madhapur", "500081") },
        }, HttpStatusCode.Created);
        var businessId = business.Id();
        var locations = business.GetProperty("locations").EnumerateArray().Select(l => l.Id()).ToArray();

        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        foreach (var locationId in locations)
        {
            await buyer.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/buyer/connections/{sent.Id()}/locations/{locationId}", null, HttpStatusCode.NoContent);
        }

        Assert.Equal("cancelled", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.buyer_connection_requests where id = @id", sent.Id()));

        await buyer.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/buyer/business/locations/{locations[0]}", null, HttpStatusCode.NoContent);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select archived_at is not null from public.buyer_locations where id = @id", locations[0]));

        var (_, helperId) = await CreateBuyerAsync("writes-helper");
        var memberId = await IntegrationDatabase.ScalarAsync<Guid>(
            $"insert into public.buyer_business_members (business_id, user_id, name, role, status) values (@id, '{helperId}', 'Helper', 'staff', 'active') returning id",
            businessId);
        await buyer.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/buyer/business/members/{memberId}", null, HttpStatusCode.NoContent);
        Assert.Equal("removed", await IntegrationDatabase.ScalarAsync<string>(
            "select status::text from public.buyer_business_members where id = @id", memberId));
    }

    [IntegrationFact]
    public async Task TwoAdminsDemotingEachOtherAtOnceLeaveOneAdmin()
    {
        var (first, _) = await CreateBuyerAsync("admins-first");
        using var _first = first;
        var business = await first.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "Two admins",
            locations = new[] { Outlet("Kondapur", "500084") },
        }, HttpStatusCode.Created);
        var firstMemberId = business.GetProperty("me").GetProperty("memberId").GetGuid();
        var (second, secondUserId) = await CreateBuyerAsync("admins-second");
        using var _second = second;
        var secondMemberId = await IntegrationDatabase.ScalarAsync<Guid>(
            $"insert into public.buyer_business_members (business_id, user_id, name, role, status) values (@id, '{secondUserId}', 'Second', 'admin', 'active') returning id",
            business.Id());

        async Task<HttpStatusCode> Demote(HttpClient admin, Guid memberId)
        {
            using var response = await admin.PatchAsJsonAsync($"/api/v1/buyer/business/members/{memberId}", new { role = "accounts" });
            return response.StatusCode;
        }

        // Both demotions queue behind a held lock on the business, so they always overlap.
        await using var blocker = new NpgsqlConnection(IntegrationDatabase.ConnectionString);
        await blocker.OpenAsync();
        Task<HttpStatusCode[]> demotions;
        await using (var transaction = await blocker.BeginTransactionAsync())
        {
            int blockerPid;
            await using (var lockBusiness = new NpgsqlCommand("select pg_backend_pid() from public.buyer_businesses where id = @id for update", blocker, transaction))
            {
                lockBusiness.Parameters.AddWithValue("id", business.Id());
                blockerPid = (int)(await lockBusiness.ExecuteScalarAsync())!;
            }

            demotions = Task.WhenAll(Demote(first, secondMemberId), Demote(second, firstMemberId));
            await WaitForWaitersAsync(blockerPid, 2);
            await transaction.CommitAsync();
        }

        var results = await demotions;
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(1, results.Count(s => s == HttpStatusCode.Conflict));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_business_members where business_id = @id and role = 'admin' and status = 'active'", business.Id()));
    }

    [IntegrationFact]
    public async Task TheLastAdminCannotBeDemotedOrRemoved()
    {
        var (admin, _) = await CreateBuyerAsync("last-admin");
        using var _admin = admin;
        var business = await admin.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "One admin",
            locations = new[] { Outlet("Kondapur", "500084") },
        }, HttpStatusCode.Created);
        var memberId = business.GetProperty("me").GetProperty("memberId").GetGuid();

        await admin.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/buyer/business/members/{memberId}", new { role = "accounts" }, HttpStatusCode.Conflict);
        await admin.SendExpectingAsync(HttpMethod.Delete, $"/api/v1/buyer/business/members/{memberId}", null, HttpStatusCode.Conflict);
        Assert.Equal("admin", await IntegrationDatabase.ScalarAsync<string>(
            "select role::text from public.buyer_business_members where id = @id and status = 'active'", memberId));
    }

    [IntegrationFact]
    public async Task RequiredOutletAddressFieldsCannotBeBlanked()
    {
        var farm = await factory.CreateFarmAsync("outlet-required");
        var zone = await CreateZoneAsync(farm, "West", "500084");
        var customerId = await farm.CreateCustomerAsync("Third Wave Kondapur");
        var outlet = await farm.Client.PostExpectingAsync($"/api/v1/customers/{customerId}/locations", Outlet("Kondapur", "500084"), HttpStatusCode.Created);
        var path = $"/api/v1/customers/{customerId}/locations/{outlet.Id()}";
        const string Row = "select address_line1 || '|' || city || '|' || postal_code || '|' || coalesce(delivery_zone_id::text, '') from public.customer_locations where id = @id";
        var before = await IntegrationDatabase.ScalarAsync<string>(Row, outlet.Id());
        Assert.EndsWith($"|{zone}", before, StringComparison.Ordinal);

        foreach (var (field, body) in new (string, object)[]
        {
            ("addressLine1", new { addressLine1 = "" }),
            ("city", new { city = "  " }),
            ("postalCode", new { postalCode = "" }),
        })
        {
            var problem = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, body, HttpStatusCode.BadRequest);
            Assert.True(problem.GetProperty("errors").TryGetProperty(field, out _), $"No {field} error: {problem}");
        }

        Assert.Equal(before, await IntegrationDatabase.ScalarAsync<string>(Row, outlet.Id()));

        var moved = await farm.Client.SendExpectingAsync(HttpMethod.Patch, path, new { city = "Pune" }, HttpStatusCode.OK);
        Assert.Equal("Pune", moved.Text("city"));
    }

    [IntegrationFact]
    public async Task OutletsAlreadyApprovedJoinAnAreaDrawnAroundThem()
    {
        var farm = await factory.CreateFarmAsync("chain-late-area");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "late-area", ("Gachibowli", "500032"), ("Uppal", "500039"));
        using var _buyer = buyer;
        var customerId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.buyer_connection_requests where buyer_business_id = @id", businessId);

        var west = await CreateZoneAsync(farm, "West", "500 032");

        var outlets = (await farm.Client.GetExpectingOkAsync($"/api/v1/customers/{customerId}/locations")).EnumerateArray().ToDictionary(o => o.Text("name"));
        Assert.Equal(west, outlets["Gachibowli"].GetProperty("deliveryZoneId").GetGuid());
        Assert.False(outlets["Gachibowli"].GetProperty("outsideArea").GetBoolean());
        Assert.Equal(JsonValueKind.Null, outlets["Uppal"].GetProperty("deliveryZoneId").ValueKind);
        var zone = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/delivery-zones")).EnumerateArray());
        Assert.Equal(1, zone.GetProperty("outletCount").GetInt64());
    }

    [IntegrationFact]
    public async Task GroupsCollectSeparateCustomersUnderOneBrand()
    {
        var farm = await factory.CreateFarmAsync("chain-groups");
        var group = await farm.Client.PostExpectingAsync("/api/v1/customer-groups", new { name = "Third Wave franchise", standardDiscountPercent = 5m }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync("/api/v1/customer-groups", new { name = "third wave FRANCHISE" }, HttpStatusCode.BadRequest);
        var first = await farm.CreateCustomerAsync("Third Wave Koramangala");
        var second = await farm.CreateCustomerAsync("Third Wave Indiranagar");
        foreach (var customerId in new[] { first, second })
        {
            await farm.Client.SendExpectingAsync(HttpMethod.Patch, $"/api/v1/customers/{customerId}/account", new { groupId = group.Id() }, HttpStatusCode.OK);
        }

        var listed = Assert.Single((await farm.Client.GetExpectingOkAsync("/api/v1/customer-groups")).EnumerateArray());
        Assert.Equal(2, listed.GetProperty("customerIds").GetArrayLength());

        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 100m);
        var order = await farm.Client.PostExpectingAsync("/api/v1/orders", new
        {
            customerId = first,
            lines = new[] { new { productId, quantityOrdered = 1, unitPrice = 100m, taxRatePercent = 0m } },
        }, HttpStatusCode.Created);
        Assert.Equal(95m, order.GetProperty("totalAmount").GetDecimal());
    }

    [IntegrationFact]
    public async Task ApprovingAnAlreadyApprovedRequestWithACustomerRelinksIt()
    {
        var farm = await factory.CreateFarmAsync("chain-relink");
        await CreateZoneAsync(farm, "Central", "500034");
        var (buyer, businessId) = await ConnectedChainAsync(farm, "relink", ("Banjara Hills", "500034"));
        using var _buyer = buyer;
        var requestId = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.buyer_connection_requests where buyer_business_id = @id", businessId);
        var kokapet = (await buyer.PostExpectingAsync("/api/v1/buyer/business/locations", Outlet("Kokapet", "500075"), HttpStatusCode.Created)).Id();
        await buyer.PostExpectingAsync($"/api/v1/buyer/connections/{requestId}/locations", new { locationIds = new[] { kokapet } }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync(
            "update public.buyer_connection_requests set customer_id = null where id = @id",
            ("id", requestId));
        var customerId = await farm.CreateCustomerAsync("Chain relink account");

        var other = await factory.CreateFarmAsync("chain-relink-other");
        var otherCustomer = await other.CreateCustomerAsync("Someone else's cafe");
        await other.Client.PostExpectingAsync(
            $"/api/v1/buyer-connect/requests/{requestId}/approve", new { customerId = otherCustomer }, HttpStatusCode.NotFound);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select customer_id is null and status::text = 'approved' from public.buyer_connection_requests where id = @id", requestId));

        var relinked = await farm.Client.PostExpectingAsync(
            $"/api/v1/buyer-connect/requests/{requestId}/approve", new { customerId }, HttpStatusCode.OK);

        Assert.Equal(customerId, relinked.GetProperty("customerId").GetGuid());
        Assert.Equal(customerId, await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.buyer_connection_requests where id = @id", requestId));
        Assert.Equal(customerId, await IntegrationDatabase.ScalarAsync<Guid>(
            "select customer_id from public.customer_locations where buyer_location_id = @id and status = 'active'", kokapet));
    }

    private static object Outlet(string name, string postalCode) => new
    {
        name,
        address = $"{name} road",
        city = "Hyderabad",
        postalCode,
        contactName = "Asha Rao",
        phone = "+91 98480 11223",
    };

    /// <summary>Waits until this many sessions are queued, directly or behind each other, on the blocker's locks.</summary>
    private static async Task WaitForWaitersAsync(int blockerPid, int count)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        long waiting;
        do
        {
            await Task.Delay(50);
            await using var probe = new NpgsqlConnection(IntegrationDatabase.ConnectionString);
            await probe.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                with recursive waiting(pid) as (
                    select a.pid from pg_stat_activity a where @blocker = any(pg_blocking_pids(a.pid))
                    union
                    select a.pid from pg_stat_activity a join waiting w on w.pid = any(pg_blocking_pids(a.pid))
                )
                select count(*) from waiting
                """, probe);
            cmd.Parameters.AddWithValue("blocker", blockerPid);
            waiting = (long)(await cmd.ExecuteScalarAsync())!;
        }
        while (waiting < count && DateTime.UtcNow < deadline);

        Assert.True(waiting >= count, $"Only {waiting} of {count} requests waited on the lock.");
    }

    private static DateOnly NextDay(DayOfWeek day)
    {
        var date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        while (date.DayOfWeek != day)
        {
            date = date.AddDays(1);
        }

        return date;
    }

    private static async Task<Guid> CreateZoneAsync(TestFarm farm, string name, params string[] postalCodes)
    {
        var zone = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name,
            deliveryDays = new[] { 1, 4 },
            minimumOrderAmount = 0m,
            postalCodes,
        }, HttpStatusCode.Created);
        return zone.Id();
    }

    /// <summary>A chain whose outlets the farm has approved.</summary>
    private async Task<(HttpClient Buyer, Guid BusinessId)> ConnectedChainAsync(TestFarm farm, string label, params (string Name, string PostalCode)[] outlets)
    {
        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var (buyer, _) = await CreateBuyerAsync(label);
        var business = await buyer.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = $"Chain {label}",
            locations = outlets.Select(o => Outlet(o.Name, o.PostalCode)).ToArray(),
        }, HttpStatusCode.Created);
        var sent = await buyer.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new { }, HttpStatusCode.OK);
        return (buyer, business.Id());
    }

    private async Task<(HttpClient Client, Guid UserId)> CreateBuyerAsync(string label)
    {
        var email = $"buyer-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        return (factory.CreateClient(TestTokens.Issue(userId, email)), userId);
    }
}
