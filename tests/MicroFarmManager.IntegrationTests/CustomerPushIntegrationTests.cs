using System.Collections.Concurrent;
using MicroFarmManager.Infrastructure.Push;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MicroFarmManager.IntegrationTests;

[Collection(ApiCollection.Name)]
public sealed class CustomerPushIntegrationTests(ApiFactory factory)
{
    private sealed class FakeSender : IPushSender
    {
        public ConcurrentBag<(string Token, string Title, string Route)> Sent { get; } = [];

        public PushResult Result { get; set; } = PushResult.Sent;

        public Task<PushResult> SendAsync(string deviceToken, string title, string body, IReadOnlyDictionary<string, string> data, CancellationToken cancellationToken)
        {
            if (Result == PushResult.Sent)
            {
                Sent.Add((deviceToken, title, data["route"]));
            }

            return Task.FromResult(Result);
        }
    }

    [IntegrationTheory]
    [InlineData("on", false, true, null)]
    [InlineData("off", false, false, "off")]
    [InlineData("test", false, false, "not_test_user")]
    [InlineData("test", true, true, null)]
    public async Task TheFarmsModeDecidesWhoIsSentTo(string mode, bool tester, bool expectSent, string? skipReason)
    {
        var (id, token) = await SeedAsync(mode, tester);
        var sender = new FakeSender();
        await DrainAsync(sender);
        await DrainAsync(sender);

        Assert.Equal(expectSent ? 1 : 0, sender.Sent.Count(s => s.Token == token));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select (sent_at is not null) = @sent and skip_reason is not distinct from @reason::text from public.customer_push_outbox where id = @id",
            ("sent", expectSent), ("reason", (object?)skipReason ?? DBNull.Value), ("id", id)));
    }

    [IntegrationFact]
    public async Task ADeadTokenIsInvalidatedAndNotRetried()
    {
        var (id, token) = await SeedAsync("on");
        await DrainAsync(new FakeSender { Result = PushResult.InvalidToken });

        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select invalidated_at is not null and invalid_reason = 'unregistered' from public.app_device_tokens where token = @token", ("token", token)));
        Assert.Equal("no_token", await IntegrationDatabase.ScalarAsync<string>(
            "select skip_reason from public.customer_push_outbox where id = @id", id));
    }

    [IntegrationFact]
    public async Task AFailedSendIsRetriedAfterAWait()
    {
        var (id, token) = await SeedAsync("on");
        var sender = new FakeSender { Result = PushResult.Failed };
        await DrainAsync(sender);
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select attempts = 1 and sent_at is null and skip_reason is null and claimed_until > now() from public.customer_push_outbox where id = @id", id));

        sender.Result = PushResult.Sent;
        await DrainAsync(sender);
        Assert.DoesNotContain(sender.Sent, s => s.Token == token);

        await IntegrationDatabase.ExecuteAsync(
            "update public.customer_push_outbox set claimed_until = now() - interval '1 second' where id = @id", ("id", id));
        await DrainAsync(sender);
        Assert.Single(sender.Sent, s => s.Token == token);
    }

    [IntegrationFact]
    public async Task AnExpiredOrHeldPushIsNotSent()
    {
        var (expired, expiredToken) = await SeedAsync("on", sendAfter: TimeSpan.FromHours(-2), keep: TimeSpan.FromHours(1));
        var (held, heldToken) = await SeedAsync("on", sendAfter: TimeSpan.FromHours(1), keep: TimeSpan.FromHours(1));
        var sender = new FakeSender();
        await DrainAsync(sender);

        Assert.DoesNotContain(sender.Sent, s => s.Token == expiredToken || s.Token == heldToken);
        Assert.Equal("expired", await IntegrationDatabase.ScalarAsync<string>(
            "select skip_reason from public.customer_push_outbox where id = @id", expired));
        Assert.True(await IntegrationDatabase.ScalarAsync<bool>(
            "select attempts = 0 and skip_reason is null from public.customer_push_outbox where id = @id", held));
    }

    [IntegrationFact]
    public async Task LastBoxPushRequiresMarketingConsentAtSendTime()
    {
        var (id, token) = await SeedAsync("on");
        await IntegrationDatabase.ExecuteAsync(
            "update public.customer_push_outbox set kind = 'last_box' where id = @id", ("id", id));

        var sender = new FakeSender();
        await DrainAsync(sender);

        Assert.DoesNotContain(sender.Sent, sent => sent.Token == token);
        Assert.Equal("superseded", await IntegrationDatabase.ScalarAsync<string>(
            "select skip_reason from public.customer_push_outbox where id = @id", id));
    }

    private static async Task DrainAsync(IPushSender sender)
    {
        await using var dataSource = NpgsqlDataSource.Create(IntegrationDatabase.ApiConnectionString!);
        await new CustomerPushWorker(dataSource, sender, NullLogger<CustomerPushWorker>.Instance).DrainAsync(CancellationToken.None);
    }

    private async Task<(Guid Id, string Token)> SeedAsync(
        string mode, bool tester = false, TimeSpan? sendAfter = null, TimeSpan? keep = null)
    {
        var farm = await factory.CreateFarmAsync("custpush");
        var phone = $"+919{Random.Shared.NextInt64(100_000_000, 999_999_999)}";
        var userId = await IntegrationDatabase.CreatePhoneAuthUserAsync(phone);
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.shiso_customers (user_id, name, phone) values (@user, 'Push customer', @phone) on conflict (user_id) do nothing",
            ("user", userId), ("phone", phone));
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.branded_app_settings (organization_id, customer_push_mode, customer_push_test_user_ids)
            values (@org, @mode, @testers)
            on conflict (organization_id) do update
            set customer_push_mode = excluded.customer_push_mode,
                customer_push_test_user_ids = excluded.customer_push_test_user_ids
            """,
            ("org", farm.OrganizationId), ("mode", mode), ("testers", tester ? new[] { userId } : Array.Empty<Guid>()));
        var token = $"fcm-customer-{Guid.NewGuid():N}";
        await IntegrationDatabase.ExecuteAsync(
            "insert into public.app_device_tokens (token, user_id, app_scope, platform, permission) values (@token, @user, @scope, 'android', 'granted')",
            ("token", token), ("user", userId), ("scope", $"branded:{farm.OrganizationId:D}"));
        var id = Guid.NewGuid();
        await IntegrationDatabase.ExecuteAsync("""
            insert into public.customer_push_outbox (
                id, organization_id, user_id, kind, dedupe_key, title, body, data, send_after, expires_at)
            values (@id, @org, @user, 'delivered', @id::text, 'Delivered', 'Body', '{"route":"subscriptions"}',
                    now() + @after, now() + @after + @keep)
            """,
            ("id", id), ("org", farm.OrganizationId), ("user", userId),
            ("after", sendAfter ?? TimeSpan.FromSeconds(-1)), ("keep", keep ?? TimeSpan.FromHours(1)));
        return (id, token);
    }
}
