using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MicroFarmManager.Infrastructure.Push;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class BuyerPushIntegrationTests(ApiFactory factory)
{
    private const string Devices = "/api/v1/buyer/devices";

    private sealed record Push(string Token, string Title, string Body, IReadOnlyDictionary<string, string> Data);

    private sealed class FakeSender : IPushSender
    {
        public ConcurrentBag<Push> Sent { get; } = [];

        public HashSet<string> Invalid { get; } = [];

        public Task<PushResult> SendAsync(string deviceToken, string title, string body, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken)
        {
            if (Invalid.Contains(deviceToken))
            {
                return Task.FromResult(PushResult.InvalidToken);
            }

            Sent.Add(new Push(deviceToken, title, body, data));
            return Task.FromResult(PushResult.Sent);
        }

        public List<Push> To(string token) => Sent.Where(p => p.Token == token).ToList();
    }

    [IntegrationFact]
    public async Task FarmDecisionsArePushedToTheMembersWhoCoverTheOutlet()
    {
        var farm = await factory.CreateFarmAsync("push");
        var farmName = await IntegrationDatabase.ScalarAsync<string>("select name from public.organizations where id = @id", farm.OrganizationId);
        await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = "West Hyderabad",
            deliveryDays = new[] { 0, 1, 2, 3, 4, 5, 6 },
            cutoffDaysBefore = 1,
            cutoffTime = "23:59",
            minimumOrderAmount = 0m,
            postalCodes = new[] { "500034" },
        }, HttpStatusCode.Created);
        var productId = await farm.CreateProductAsync(await farm.CreateVarietyAsync(await farm.CreateCropAsync()), unitPrice: 150m);

        var (admin, _) = await BuyerAsync("push-admin");
        using var _admin = admin;
        var business = await admin.PostExpectingAsync("/api/v1/buyer/business", new
        {
            name = "Third Wave push",
            yourName = "Asha Rao",
            locations = new[]
            {
                new { name = "Banjara Hills", address = "Road No. 12", city = "Hyderabad", postalCode = "500034", contactName = "Asha", phone = "+91 98480 11223" },
                new { name = "Indiranagar", address = "100 ft Road", city = "Bengaluru", postalCode = "560038", contactName = "Asha", phone = "+91 98480 11223" },
            },
        }, HttpStatusCode.Created);
        var outlets = business.GetProperty("locations").EnumerateArray().ToDictionary(l => l.Text("name"), l => l.Id());
        var (banjara, indiranagar) = (outlets["Banjara Hills"], outlets["Indiranagar"]);

        var tokens = new Dictionary<string, string>();
        async Task<HttpClient> Register(string who, HttpClient client)
        {
            tokens[who] = $"fcm-{who}-{Guid.NewGuid():N}";
            await client.SendExpectingAsync(HttpMethod.Post, Devices, new { token = tokens[who], platform = "android" }, HttpStatusCode.NoContent);
            return client;
        }

        await Register("admin", admin);
        using var banjaraStaff = await Register("banjaraStaff", await MemberAsync(business.Id(), "staff", banjara));
        using var otherStaff = await Register("otherStaff", await MemberAsync(business.Id(), "staff", indiranagar));
        using var accounts = await Register("accounts", await MemberAsync(business.Id(), "accounts", null));
        await admin.SendExpectingAsync(HttpMethod.Post, Devices, new { token = "short", platform = "android" }, HttpStatusCode.BadRequest);

        var sender = new FakeSender();
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        var worker = new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance);

        var code = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect")).Text("code");
        var sent = await admin.PostExpectingAsync("/api/v1/buyer/connections", new { code }, HttpStatusCode.Created);
        var rows = (await farm.Client.GetExpectingOkAsync("/api/v1/buyer-connect/requests")).EnumerateArray().Single(r => r.Id() == sent.Id())
            .GetProperty("outlets").EnumerateArray().ToDictionary(o => o.Text("name"), o => o.Id());
        await farm.Client.PostExpectingAsync($"/api/v1/buyer-connect/requests/{sent.Id()}/approve", new
        {
            locations = new object[]
            {
                new { id = rows["Banjara Hills"], approve = true },
                new { id = rows["Indiranagar"], approve = false, reason = "We do not deliver to Bengaluru yet." },
            },
        }, HttpStatusCode.OK);
        await worker.DrainAsync(CancellationToken.None);
        var decisions = sender.To(tokens["admin"]).ToDictionary(p => p.Title);
        Assert.Equal("Order for Banjara Hills from their catalog.", decisions[$"{farmName} delivers to Banjara Hills"].Body);
        Assert.Equal("We do not deliver to Bengaluru yet.", decisions[$"{farmName} can’t deliver to Indiranagar"].Body);
        Assert.Equal(("outlet", farm.OrganizationId.ToString()), (decisions[$"{farmName} delivers to Banjara Hills"].Data["type"], decisions[$"{farmName} delivers to Banjara Hills"].Data["targetId"]));
        Assert.Empty(sender.To(tokens["banjaraStaff"]));
        Assert.Empty(sender.To(tokens["accounts"]));

        var confirmed = await PlaceAsync(admin, farm, banjara, productId);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{confirmed.Id()}/status", new { status = "confirmed" }, HttpStatusCode.OK);
        var cancelledByBuyer = await PlaceAsync(admin, farm, banjara, productId);
        await admin.PostExpectingAsync($"/api/v1/buyer/orders/{cancelledByBuyer.Id()}/cancel", new { }, HttpStatusCode.OK);
        var declined = await PlaceAsync(admin, farm, banjara, productId);
        await farm.Client.PostExpectingAsync($"/api/v1/orders/{declined.Id()}/cancel", new { reason = "Out of sunflower." }, HttpStatusCode.OK);
        await worker.DrainAsync(CancellationToken.None);

        var confirmedNumber = confirmed.Text("number").ToUpperInvariant();
        var declinedNumber = declined.Text("number").ToUpperInvariant();
        var orderPush = Assert.Single(sender.To(tokens["banjaraStaff"]), p => p.Title == $"{confirmedNumber} confirmed");
        Assert.StartsWith($"{farmName} confirmed your delivery for ", orderPush.Body, StringComparison.Ordinal);
        Assert.Equal(("order", confirmed.Id().ToString()), (orderPush.Data["type"], orderPush.Data["targetId"]));
        Assert.Contains(sender.To(tokens["admin"]), p => p.Title == $"{farmName} declined {declinedNumber}");
        Assert.DoesNotContain(sender.Sent, p => p.Title.Contains(cancelledByBuyer.Text("number").ToUpperInvariant(), StringComparison.Ordinal));
        Assert.Empty(sender.To(tokens["otherStaff"]));
        Assert.Empty(sender.To(tokens["accounts"]));

        var asked = await admin.PostExpectingAsync("/api/v1/buyer/credit-requests", new { farmId = farm.OrganizationId, locationId = banjara, netDays = 15 }, HttpStatusCode.OK);
        await farm.Client.PostExpectingAsync($"/api/v1/credit-requests/{asked.Id()}/offer", new { netDays = 30, creditLimit = 150000m }, HttpStatusCode.OK);
        sender.Invalid.Add(tokens["admin"]);
        await worker.DrainAsync(CancellationToken.None);
        var offer = Assert.Single(sender.To(tokens["accounts"]));
        Assert.Equal($"Credit offer from {farmName}", offer.Title);
        Assert.Equal("Net 30 with a ₹1,50,000 limit. Review and accept in Invoices.", offer.Body);
        Assert.DoesNotContain(sender.To(tokens["banjaraStaff"]), p => p.Title.StartsWith("Credit", StringComparison.Ordinal));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>("select count(*) from public.buyer_push_tokens where user_id in (select user_id from public.buyer_business_members where business_id = @id and role = 'admin')", business.Id()));

        await accounts.SendExpectingAsync(HttpMethod.Post, $"{Devices}/unregister", new { token = tokens["accounts"] }, HttpStatusCode.NoContent);
        await farm.Client.PostExpectingAsync($"/api/v1/credit-requests/{asked.Id()}/decline", new { reason = "Changed our mind." }, HttpStatusCode.OK);
        await worker.DrainAsync(CancellationToken.None);
        Assert.Single(sender.To(tokens["accounts"]));
        Assert.Equal(0L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_push_outbox where buyer_business_id = @id and sent_at is null", business.Id()));
    }

    private sealed class LockProbeSender(Guid outboxId, string probeToken) : IPushSender
    {
        public bool Probed { get; private set; }

        public PostgresException? LockError { get; private set; }

        public async Task<PushResult> SendAsync(string deviceToken, string title, string body, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken)
        {
            if (deviceToken == probeToken)
            {
                Probed = true;
                await using var connection = new NpgsqlConnection(IntegrationDatabase.ConnectionString);
                await connection.OpenAsync(cancellationToken);
                await using var command = new NpgsqlCommand("select 1 from public.buyer_push_outbox where id = @id for update nowait", connection);
                command.Parameters.AddWithValue("id", outboxId);
                try
                {
                    await command.ExecuteScalarAsync(cancellationToken);
                }
                catch (PostgresException ex)
                {
                    LockError = ex;
                }
            }

            return PushResult.Sent;
        }
    }

    private sealed class FlakySender(string flakyToken) : IPushSender
    {
        private bool _thrown;

        public ConcurrentBag<string> Sent { get; } = [];

        public Task<PushResult> SendAsync(string deviceToken, string title, string body, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken)
        {
            if (deviceToken == flakyToken && !_thrown)
            {
                _thrown = true;
                throw new HttpRequestException("FCM unreachable");
            }

            Sent.Add(deviceToken);
            return Task.FromResult(PushResult.Sent);
        }
    }

    [IntegrationFact]
    public async Task PushesAreSentWithoutHoldingTheOutboxRowLocked()
    {
        var (outboxId, token) = await SeedOutboxRowAsync("lock");
        var sender = new LockProbeSender(outboxId, token);
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        var worker = new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance);

        await worker.DrainAsync(CancellationToken.None);

        Assert.True(sender.Probed);
        Assert.Null(sender.LockError);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select sent_at is not null and claimed_until is null from public.buyer_push_outbox where id = @id", outboxId));
    }

    [IntegrationFact]
    public async Task ASenderFailureIsRetriedOnceLaterNotResentForever()
    {
        var (outboxId, token) = await SeedOutboxRowAsync("flaky");
        var sender = new FlakySender(token);
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        var worker = new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance);

        await worker.DrainAsync(CancellationToken.None);
        await worker.DrainAsync(CancellationToken.None);

        Assert.DoesNotContain(token, sender.Sent);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select attempts = 1 and sent_at is null and claimed_until > now() from public.buyer_push_outbox where id = @id", outboxId));

        await IntegrationDatabase.ExecuteAsync(
            "update public.buyer_push_outbox set claimed_until = now() - interval '1 second' where id = @id",
            ("id", outboxId));
        await worker.DrainAsync(CancellationToken.None);
        await worker.DrainAsync(CancellationToken.None);

        Assert.Single(sender.Sent, t => t == token);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select attempts = 2 and sent_at is not null and claimed_until is null from public.buyer_push_outbox where id = @id", outboxId));
    }

    [IntegrationFact]
    public async Task APushForOneMemberReachesOnlyThatMember()
    {
        var (outboxId, token) = await SeedOutboxRowAsync("targeted");
        var businessId = await IntegrationDatabase.ScalarAsync<Guid>("select buyer_business_id from public.buyer_push_outbox where id = @id", outboxId);
        var otherId = await IntegrationDatabase.CreateAuthUserAsync($"buyer-other-{Guid.NewGuid().ToString("N")[..12]}@integration.test");
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_business_members (business_id, user_id, name, role, status) values (@business, @user, 'Other', 'admin', 'active')",
            ("business", businessId),
            ("user", otherId));
        var otherToken = $"fcm-other-{Guid.NewGuid():N}";
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_push_tokens (token, user_id, platform) values (@token, @user, 'android')", ("token", otherToken), ("user", otherId));
        await IntegrationDatabase.ExecuteAsync(
            "update public.buyer_push_outbox set user_id = (select user_id from public.buyer_push_tokens where token = @token) where id = @id",
            ("token", token),
            ("id", outboxId));
        var sender = new FakeSender();
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        var worker = new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance);

        await worker.DrainAsync(CancellationToken.None);

        Assert.Single(sender.To(token));
        Assert.Empty(sender.To(otherToken));
    }

    [IntegrationFact]
    public async Task APoisonPayloadDoesNotStallTheBatch()
    {
        var (poisonId, poisonToken) = await SeedOutboxRowAsync("poison", data: "[1,2]", age: TimeSpan.FromMinutes(1));
        var (goodId, goodToken) = await SeedOutboxRowAsync("good");
        var sender = new FlakySender(flakyToken: "");
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        var worker = new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance);

        await worker.DrainAsync(CancellationToken.None);

        Assert.Single(sender.Sent, t => t == goodToken);
        Assert.DoesNotContain(poisonToken, sender.Sent);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select sent_at is not null and claimed_until is null from public.buyer_push_outbox where id = @id", goodId));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select attempts = 5 and claimed_until is null and sent_at is null from public.buyer_push_outbox where id = @id", poisonId));

        await worker.DrainAsync(CancellationToken.None);

        Assert.Single(sender.Sent, t => t == goodToken);
        Assert.DoesNotContain(poisonToken, sender.Sent);
    }

    [IntegrationFact]
    public async Task ARowWhoseTokenCleanupFailsBacksOffAndTheNextRowStillSends()
    {
        var (failingId, failingToken) = await SeedOutboxRowAsync("cleanup-fails", age: TimeSpan.FromMinutes(1));
        var (nextId, nextToken) = await SeedOutboxRowAsync("cleanup-next");
        var sender = new FakeSender();
        sender.Invalid.Add(failingToken);
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString + ";Options=-c lock_timeout=1500");
        var worker = new BuyerPushWorker(dataSource, sender, NullLogger<BuyerPushWorker>.Instance);

        await using var blocker = new NpgsqlConnection(IntegrationDatabase.ConnectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        try
        {
            await using (var lockToken = new NpgsqlCommand("select 1 from public.buyer_push_tokens where token = @token for update", blocker, transaction))
            {
                lockToken.Parameters.AddWithValue("token", failingToken);
                await lockToken.ExecuteScalarAsync();
            }

            await worker.DrainAsync(CancellationToken.None);
        }
        finally
        {
            await transaction.RollbackAsync();
        }

        Assert.Single(sender.To(nextToken));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select sent_at is not null and claimed_until is null from public.buyer_push_outbox where id = @id", nextId));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select attempts = 1 and sent_at is null and claimed_until > now() from public.buyer_push_outbox where id = @id", failingId));
        Assert.Equal(1L, await IntegrationDatabase.ScalarAsync<long>(
            "select count(*) from public.buyer_push_tokens where user_id = (select created_by from public.buyer_businesses where id = (select buyer_business_id from public.buyer_push_outbox where id = @id))",
            failingId));
    }

    private static async Task<(Guid OutboxId, string Token)> SeedOutboxRowAsync(string label, string data = "{}", TimeSpan age = default)
    {
        var userId = await IntegrationDatabase.CreateAuthUserAsync($"buyer-lease-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test");
        var businessId = await IntegrationDatabase.ScalarAsync<Guid>(
            "insert into public.buyer_businesses (name, created_by) values ('Lease test', @id) returning id", userId);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_business_members (business_id, user_id, name, role, status) values (@business, @user, 'Lease', 'admin', 'active')",
            ("business", businessId),
            ("user", userId));
        var token = $"fcm-lease-{label}-{Guid.NewGuid():N}";
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_push_tokens (token, user_id, platform) values (@token, @user, 'android')",
            ("token", token),
            ("user", userId));
        var outboxId = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_push_outbox (id, buyer_business_id, kind, audience, title, body, data, created_at) values (@id, @business, 'order', 'owners', 'Lease test', 'Lease test body', @data::jsonb, now() - @age)",
            ("id", outboxId),
            ("business", businessId),
            ("data", data),
            ("age", age));
        return (outboxId, token);
    }

    private async Task<(HttpClient Client, Guid UserId)> BuyerAsync(string label)
    {
        var email = $"buyer-{label}-{Guid.NewGuid().ToString("N")[..12]}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);
        return (factory.CreateClient(TestTokens.Issue(userId, email)), userId);
    }

    private async Task<HttpClient> MemberAsync(Guid businessId, string role, Guid? locationId)
    {
        var (client, userId) = await BuyerAsync($"push-{role}");
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.buyer_business_members (business_id, user_id, name, role, location_ids, status) values (@business, @user, @role, @role, @locations, 'active')",
            ("business", businessId),
            ("user", userId),
            ("role", role),
            ("locations", locationId is { } id ? new[] { id } : Array.Empty<Guid>()));
        return client;
    }

    private static async Task<JsonElement> PlaceAsync(HttpClient buyer, TestFarm farm, Guid locationId, Guid productId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/buyer/orders")
        {
            Content = JsonContent.Create(new
            {
                farmId = farm.OrganizationId,
                locationId,
                deliveryDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3),
                lines = new[] { new { productId, quantity = 4 } },
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await buyer.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"Expected Created, got {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }
}
