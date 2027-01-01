using System.Security.Claims;
using System.Text;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Api.Hosting;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Npgsql;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class JwtSecretPolicyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void MissingSecretSelectsJwks(string? secret)
    {
        Assert.Null(JwtSecretPolicy.Resolve(secret, isDevelopment: false));
    }

    [Fact]
    public void DevelopmentAcceptsAnySecret()
    {
        Assert.Equal("short", JwtSecretPolicy.Resolve("short", isDevelopment: true));
    }

    [Theory]
    [InlineData("YOUR_SUPABASE_JWT_SECRET")]
    [InlineData("too-short-secret")]
    public void UnsafeSecretsFailOutsideDevelopment(string secret)
    {
        Assert.Throws<InvalidOperationException>(() => JwtSecretPolicy.Resolve(secret, isDevelopment: false));
    }

    [Fact]
    public void StrongSecretIsAcceptedOutsideDevelopment()
    {
        var secret = new string('k', JwtSecretPolicy.MinimumSecretBytes);

        Assert.Equal(secret, JwtSecretPolicy.Resolve(secret, isDevelopment: false));
    }
}

public sealed class TelemetryRedactionTests
{
    [Theory]
    [InlineData("?ticket=abc&x=1", "?ticket=[Filtered]&x=1")]
    [InlineData("https://api.example.com/api/v1/realtime/stream?access_token=eyJ.a.b", "https://api.example.com/api/v1/realtime/stream?access_token=[Filtered]")]
    [InlineData("a=1&ACCESS_TOKEN=secret#frag", "a=1&ACCESS_TOKEN=[Filtered]#frag")]
    [InlineData("?search=ticket", "?search=ticket")]
    [InlineData("?myticket=keep", "?myticket=keep")]
    [InlineData("?hub.mode=subscribe&hub.verify_token=abc&hub.challenge=1", "?hub.mode=subscribe&hub.verify_token=[Filtered]&hub.challenge=1")]
    [InlineData("/api/v1/whatsapp/webhook?hub%2Everify_token=abc", "/api/v1/whatsapp/webhook?hub%2Everify_token=[Filtered]")]
    [InlineData("?hubXverify_token=keep", "?hubXverify_token=keep")]
    public void SecretQueryValuesAreRedacted(string input, string expected)
    {
        Assert.Equal(expected, TelemetryRedaction.Redact(input));
    }

    [Fact]
    public void EmptyValuesPassThrough()
    {
        Assert.Null(TelemetryRedaction.Redact(null));
        Assert.Equal(string.Empty, TelemetryRedaction.Redact(string.Empty));
    }
}

public sealed class RealtimeTicketStoreTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static ClaimsPrincipal User(string? farmId = null)
    {
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()), new("exp", "1790000000") };
        if (farmId is not null)
        {
            claims.Add(new Claim("farm_id", farmId));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer", "sub", "role"));
    }

    [Fact]
    public void TicketIsSingleUseAndCarriesClaims()
    {
        var store = new RealtimeTicketStore(new ManualClock());
        var user = User();
        var organizationId = Guid.NewGuid();

        var issued = store.Issue(user, organizationId);
        Assert.NotNull(issued);
        Assert.Equal(43, issued.Value.Ticket.Length);

        var principal = store.Redeem(issued.Value.Ticket);
        Assert.NotNull(principal);
        Assert.True(principal.Identity!.IsAuthenticated);
        Assert.Equal(user.FindFirstValue("sub"), principal.FindFirstValue("sub"));
        Assert.Equal("1790000000", principal.FindFirstValue("exp"));
        Assert.Equal(organizationId.ToString(), principal.FindFirstValue("farm_id"));

        Assert.Null(store.Redeem(issued.Value.Ticket));
    }

    [Fact]
    public void TicketIsPinnedToTheIssuingOrganization()
    {
        var store = new RealtimeTicketStore(new ManualClock());
        var organizationId = Guid.NewGuid();

        var issued = store.Issue(User(Guid.NewGuid().ToString()), organizationId)!.Value;
        var principal = store.Redeem(issued.Ticket)!;

        Assert.Equal([organizationId.ToString()], principal.FindAll("farm_id").Select(c => c.Value));
    }

    [Fact]
    public void ExpiredTicketIsRejected()
    {
        var clock = new ManualClock();
        var store = new RealtimeTicketStore(clock);
        var issued = store.Issue(User(), Guid.NewGuid())!.Value;

        Assert.Equal(clock.Now + RealtimeTicketStore.Lifetime, issued.ExpiresAt);
        clock.Now += RealtimeTicketStore.Lifetime;

        Assert.Null(store.Redeem(issued.Ticket));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    public void UnknownTicketIsRejected(string? ticket)
    {
        Assert.Null(new RealtimeTicketStore(new ManualClock()).Redeem(ticket));
    }
}

public sealed class PostgresProblemsTests
{
    [Theory]
    [InlineData("uq_products_org_sku", "A product with this SKU already exists.")]
    [InlineData("uq_products_org_name_weight", "A product with this name and weight already exists.")]
    [InlineData("uq_widgets_org_sku", "This SKU is already in use.")]
    [InlineData("uq_widgets_org_code", "This code is already in use.")]
    [InlineData("pk_widgets", PostgresProblems.DuplicateMessage)]
    [InlineData(null, PostgresProblems.DuplicateMessage)]
    public void UniqueViolationsNeverNameTheConstraint(string? constraint, string expected)
    {
        var message = PostgresProblems.DescribeUnique(constraint);

        Assert.Equal(expected, message);
        if (constraint is not null)
        {
            Assert.DoesNotContain(constraint, message);
        }
    }

    [Fact]
    public void AuthoredMessageKeepsOnlyTheFirstLine()
    {
        Assert.Equal("Insufficient available stock.", PostgresProblems.AuthoredMessage("Insufficient available stock.\nCONTEXT: PL/pgSQL function x"));
    }

    [Fact]
    public void AuthoredMessageIsCapped()
    {
        var message = PostgresProblems.AuthoredMessage(new string('a', 1000));

        Assert.Equal(PostgresProblems.MaxAuthoredMessageLength + 1, message.Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  \n detail")]
    public void BlankAuthoredMessageFallsBackToGenericText(string? text)
    {
        Assert.Equal("The request violates a business rule.", PostgresProblems.AuthoredMessage(text));
    }

    /// <summary>A till that sends its sales later has to know that this one is worth sending again.</summary>
    [Theory]
    [InlineData(PostgresErrorCodes.DeadlockDetected, "busy")]
    [InlineData(PostgresErrorCodes.LockNotAvailable, "busy")]
    [InlineData(PostgresErrorCodes.SerializationFailure, "busy")]
    [InlineData(PostgresErrorCodes.UniqueViolation, null)]
    public void AClashThatIsOverInAMomentSaysSo(string state, string? code)
    {
        Assert.True(PostgresProblems.TryMap(new PostgresException("clash", "ERROR", "ERROR", state), out var result));

        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal(code, problem.ProblemDetails.Extensions.TryGetValue("code", out var said) ? said : null);
    }
}

public sealed class SearchPatternTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("   ", null)]
    [InlineData(" basil ", "%basil%")]
    [InlineData("50%_off\\", "%50\\%\\_off\\\\%")]
    public void LikeWildcardsAreEscaped(string? term, string? expected)
    {
        Assert.Equal(expected, EndpointHelpers.ContainsPattern(term));
    }
}

public sealed class OnboardingAnonymousTests
{
    [Theory]
    [InlineData("true", true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData(null, false)]
    public void AnonymousClaimIsDetected(string? value, bool expected)
    {
        var claims = new List<Claim> { new("sub", Guid.NewGuid().ToString()) };
        if (value is not null)
        {
            claims.Add(new Claim("is_anonymous", value));
        }

        Assert.Equal(expected, OnboardingEndpoints.IsAnonymousUser(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"))));
    }
}

public sealed class IdempotencyBodyHashTests
{
    private static HttpRequest Request(string body, bool seekable = true)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var context = new DefaultHttpContext();
        context.Request.Body = seekable ? new MemoryStream(bytes) : new NonSeekableStream(bytes);
        return context.Request;
    }

    [Fact]
    public async Task SameBodyHashesEquallyAndRewinds()
    {
        var request = Request("""{"quantity":3}""");
        request.Body.Position = request.Body.Length;

        var first = await IdempotencyFilter.HashBodyAsync(request, CancellationToken.None);
        var second = await IdempotencyFilter.HashBodyAsync(Request("""{"quantity":3}"""), CancellationToken.None);

        Assert.Equal(64, first!.Length);
        Assert.Equal(first, second);
        Assert.Equal(request.Body.Length, request.Body.Position);
    }

    [Fact]
    public async Task DifferentBodiesHashDifferently()
    {
        Assert.NotEqual(
            await IdempotencyFilter.HashBodyAsync(Request("""{"quantity":3}"""), CancellationToken.None),
            await IdempotencyFilter.HashBodyAsync(Request("""{"quantity":4}"""), CancellationToken.None));
    }

    [Fact]
    public async Task UnbufferedBodyIsNotHashed()
    {
        Assert.Null(await IdempotencyFilter.HashBodyAsync(Request("{}", seekable: false), CancellationToken.None));
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}

public sealed class ProviderWebhookPathTests
{
    [Theory]
    [InlineData("/api/v1/integrations/stripe/webhooks/6f1c3d1e-0b5a-4c55-9a7e-3a2c1d9e8f70", true)]
    [InlineData("/api/v1/integrations/woocommerce/webhooks/6f1c3d1e-0b5a-4c55-9a7e-3a2c1d9e8f70", true)]
    [InlineData("/api/v1/integrations/whatsapp/webhooks/6f1c3d1e-0b5a-4c55-9a7e-3a2c1d9e8f70", true)]
    [InlineData("/api/v1/integrations/shopify/compliance", true)]
    [InlineData("/api/v1/integrations/stripe/return", false)]
    [InlineData("/api/v1/integrations/shopify/webhooks", false)]
    [InlineData("/api/v1/integrations/shopify/webhooksx/6f1c3d1e-0b5a-4c55-9a7e-3a2c1d9e8f70", false)]
    [InlineData("/api/v1/integrations/shopify/compliancex", false)]
    [InlineData("/api/v1/referrals/validate/x", false)]
    [InlineData("/api/v1/orders", false)]
    public void OnlySignedProviderCallbacksAreWebhooks(string path, bool expected) =>
        Assert.Equal(expected, ApiHardening.IsProviderWebhook(new PathString(path)));
}