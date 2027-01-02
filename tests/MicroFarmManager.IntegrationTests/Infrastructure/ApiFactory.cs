using System.Net.Http.Headers;
using System.Net.Http.Json;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// Hosts the real API in memory against the integration database. Tokens are
/// signed with a test HS256 secret, which the API accepts the same way it
/// accepts legacy Supabase tokens.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>
{
    public const string SupabaseUrl = "http://supabase.integration.test";
    public const string JwtSecret = "integration-tests-signing-secret-0123456789abcdef";
    public const string EncryptionKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";
    public const string ShopifyAppClientId = "mfm-integration-app";
    public const string ShopifyAppClientSecret = "shpss_mfm_app_integration_secret";

    public FakeShopifyClient Shopify { get; } = new();

    public FakeWooCommerceClient WooCommerce { get; } = new();

    public FakeRazorpayClient Razorpay { get; } = new();

    public FakeGoogleRoutes GoogleRoutes { get; } = new();

    public FakeStripeClient Stripe { get; } = new();

    public FakeWhatsAppClient WhatsApp { get; } = new();

    public FakeQuickBooksClient QuickBooks { get; } = new();

    public FakeZohoBooksClient ZohoBooks { get; } = new();

    public FakeInviteEmailSender InviteEmails { get; } = new();

    public FakeAuthUserAdmin AuthUsers { get; } = new();

    public FakeEmailSender Emails { get; } = new();

    private readonly Lazy<Task<TestFarm>> _sharedFarm;

    public ApiFactory() => _sharedFarm = new(() => CreateFarmAsync("shared"));

    /// <summary>One farm reused by read-only tests that do not care about isolation.</summary>
    public Task<TestFarm> SharedFarm => _sharedFarm.Value;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Program.cs reads these before the host is built, so they must be
        // host settings rather than app configuration added afterwards.
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Postgres", IntegrationDatabase.ApiConnectionString);
        builder.UseSetting("Supabase:Url", SupabaseUrl);
        builder.UseSetting("Supabase:JwtSecret", JwtSecret);
        builder.UseSetting("Cors:AllowedOrigins:0", "http://localhost:3000");
        builder.UseSetting("App:WebUrl", "https://panel.example.com");
        builder.UseSetting("AppDirectory:CacheSeconds", "0");
        // Every test sets up its devices from one address. PosTests checks the real limit.
        builder.UseSetting("RateLimiting:PosPairingsPerMinute", "100000");
        builder.UseSetting(SecretBox.ConfigurationKey, EncryptionKey);
        builder.UseSetting("Integrations:PublicBaseUrl", "https://api.integration.test");
        builder.UseSetting("Shopify:AppClientId", ShopifyAppClientId);
        builder.UseSetting("Shopify:AppClientSecret", ShopifyAppClientSecret);
        builder.UseSetting("Shopify:RedirectUrl", "https://app.integration.test/integrations/shopify/callback");
        builder.UseSetting("QuickBooks:ClientId", "mfm-quickbooks-integration");
        builder.UseSetting("QuickBooks:ClientSecret", "quickbooks-integration-secret");
        builder.UseSetting("QuickBooks:RedirectUrl", "https://app.integration.test/integrations/quickbooks/callback");
        builder.UseSetting("ZohoBooks:ClientId", "mfm-zoho-books-integration");
        builder.UseSetting("ZohoBooks:ClientSecret", "zoho-books-integration-secret");
        builder.UseSetting("ZohoBooks:RedirectUrl", "https://app.integration.test/integrations/zoho-books/callback");

        builder.ConfigureTestServices(services =>
        {
            // The alerts scan writes notifications on a timer, which would
            // race with assertions on notification endpoints.
            var alertsWorker = services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(OperationalAlertsWorker));
            services.Remove(alertsWorker);

            // Tests run QuickBooks and Zoho Books syncs through "Sync now" so they can assert on each run.
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(QuickBooksSyncWorker)));
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(ZohoBooksSyncWorker)));

            // Tests ask Razorpay about refunds themselves, so they know when it happens.
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(RefundCheckWorker)));
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(PosUpiQrWorker)));

            // Tests bring in the rows of a file themselves, so they can look at each step.
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(CustomerImportWorker)));

            // Tests run the rounds that keep stock and orders the same as in Shopify themselves, so they know when it happens.
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(ShopifyStockWorker)));
            services.Remove(services.Single(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationType == typeof(ShopifyOrderWorker)));

            services.RemoveAll<IQuickBooksClient>();
            services.AddSingleton<IQuickBooksClient>(QuickBooks);

            services.RemoveAll<IZohoBooksClient>();
            services.AddSingleton<IZohoBooksClient>(ZohoBooks);

            services.RemoveAll<IShopifyClient>();
            services.AddSingleton<IShopifyClient>(Shopify);

            services.RemoveAll<IWooCommerceClient>();
            services.AddSingleton<IWooCommerceClient>(WooCommerce);

            services.RemoveAll<IRazorpayClient>();
            services.AddSingleton<IRazorpayClient>(Razorpay);

            services.RemoveAll<IPlatformRazorpayClient>();
            services.AddSingleton<IPlatformRazorpayClient, FakePlatformRazorpayClient>();

            services.RemoveAll<IDodoPaymentsClient>();
            services.AddSingleton<IDodoPaymentsClient, FakeDodoPaymentsClient>();

            services.RemoveAll<IGoogleRoutes>();
            services.AddSingleton<IGoogleRoutes>(GoogleRoutes);

            services.RemoveAll<IStripeClient>();
            services.AddSingleton<IStripeClient>(Stripe);

            services.RemoveAll<IWhatsAppClient>();
            services.AddSingleton<IWhatsAppClient>(WhatsApp);

            services.RemoveAll<IInviteEmailSender>();
            services.AddSingleton<IInviteEmailSender>(InviteEmails);

            services.RemoveAll<IAuthUserAdmin>();
            services.AddSingleton<IAuthUserAdmin>(AuthUsers);

            services.RemoveAll<IEmailSender>();
            services.AddSingleton<IEmailSender>(Emails);
        });
    }

    public HttpClient CreateClient(string accessToken)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    /// <summary>
    /// A new brand with the farm module switched on, for everything that grows.
    /// </summary>
    public async Task<TestFarm> CreateFarmAsync(string label = "farm")
    {
        var farm = await CreateBrandAsync(label);
        await farm.Client.SendExpectingAsync(
            HttpMethod.Put, "/api/v1/organization/modules/farm", new { enabled = true }, System.Net.HttpStatusCode.OK);
        return farm;
    }

    /// <summary>
    /// Signs up a new user and onboards them as the owner of a new brand through
    /// the real onboarding endpoint, then returns a client whose token carries
    /// the claims the custom access token hook adds on refresh. Its modules are
    /// the defaults, so farming is off.
    /// </summary>
    public async Task<TestFarm> CreateBrandAsync(string label = "brand")
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var email = $"{label}-{suffix}@integration.test";
        var userId = await IntegrationDatabase.CreateAuthUserAsync(email);

        using var preTenantClient = CreateClient(TestTokens.Issue(userId, email));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/onboarding/organization")
        {
            Content = JsonContent.Create(new
            {
                name = $"Integration {label} {suffix}",
                slug = $"{label}-{suffix}",
                timezone = "Asia/Kolkata",
                currency = "INR",
                measurementSystem = "metric",
                country = "IN",
            }),
        };
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        using var response = await preTenantClient.SendAsync(request);
        await response.AssertStatusAsync(System.Net.HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<CreateOrganizationResponse>()
            ?? throw new InvalidOperationException("Onboarding returned an empty body.");

        var client = CreateClient(TestTokens.Issue(userId, email, created.OrganizationId, created.MembershipId));
        return new TestFarm(userId, email, created.OrganizationId, created.MembershipId, created.FacilityId, client);
    }

    /// <summary>Marks a throwaway farm so Razorpay/Stripe test keys are allowed.</summary>
    public static Task EnablePaymentsSandboxAsync(Guid organizationId) =>
        IntegrationDatabase.ExecuteAsync(
            "update public.organizations set payments_sandbox = true where id = @id",
            ("id", organizationId));
}

public sealed record TestFarm(
    Guid UserId,
    string Email,
    Guid OrganizationId,
    Guid MembershipId,
    Guid? FacilityId,
    HttpClient Client);

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFactory>
{
    public const string Name = "api";
}
