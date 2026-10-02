using System.Security.Cryptography;
using System.Text;
using MicroFarmManager.Api.Integrations;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ShopifyOAuthTests
{
    private const string Secret = "shpss_app_secret";
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 12, 0, 0, TimeSpan.Zero);

    private static ShopifyOAuth OAuth(string secret = Secret, string? scopes = null) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Shopify:AppClientId"] = "app-client",
            ["Shopify:AppClientSecret"] = secret,
            ["Shopify:RedirectUrl"] = "https://app.example.com/integrations/shopify/callback",
            ["Shopify:Scopes"] = scopes,
        }).Build());

    [Fact]
    public void StateRoundTripsUntilItExpires()
    {
        var oauth = OAuth();
        var org = Guid.NewGuid();
        var user = Guid.NewGuid();
        var facility = Guid.NewGuid();

        var state = oauth.SignState(org, user, "farm.myshopify.com", facility, autoConfirm: true, Now);
        var read = oauth.ReadState(state, Now.AddMinutes(9));

        Assert.NotNull(read);
        Assert.Equal(org, read.OrganizationId);
        Assert.Equal(user, read.UserId);
        Assert.Equal("farm.myshopify.com", read.ShopDomain);
        Assert.Equal(facility, read.FacilityId);
        Assert.True(read.AutoConfirm);
        Assert.Null(oauth.ReadState(state, Now.AddMinutes(11)));
    }

    [Fact]
    public void TamperedOrForeignStatesAreRejected()
    {
        var oauth = OAuth();
        var state = oauth.SignState(Guid.NewGuid(), Guid.NewGuid(), "farm.myshopify.com", null, false, Now);
        var (body, signature) = (state.Split('.')[0], state.Split('.')[1]);
        var otherBody = OAuth().SignState(Guid.NewGuid(), Guid.NewGuid(), "other.myshopify.com", null, false, Now).Split('.')[0];

        Assert.Null(oauth.ReadState($"{otherBody}.{signature}", Now));
        Assert.Null(oauth.ReadState($"{body}.{signature}x", Now));
        Assert.Null(oauth.ReadState(body, Now));
        Assert.Null(oauth.ReadState("", Now));
        Assert.Null(OAuth("shpss_other_secret").ReadState(state, Now));
    }

    [Fact]
    public void QuerySignaturesMatchShopifysHexHmac()
    {
        var oauth = OAuth();
        var query = new Dictionary<string, string>
        {
            ["shop"] = "farm.myshopify.com",
            ["code"] = "abc",
            ["timestamp"] = "1790000000",
            ["state"] = "s",
        };
        query["hmac"] = Convert.ToHexStringLower(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(Secret),
            "code=abc&shop=farm.myshopify.com&state=s&timestamp=1790000000"u8.ToArray()));

        Assert.True(oauth.IsValidQuerySignature(query));
        Assert.False(OAuth("shpss_other_secret").IsValidQuerySignature(query));
        Assert.False(oauth.IsValidQuerySignature(new Dictionary<string, string>(query) { ["code"] = "abd" }));
        Assert.False(oauth.IsValidQuerySignature(new Dictionary<string, string>(query) { ["hmac"] = "not-hex" }));
        Assert.False(oauth.IsValidQuerySignature(query.Where(p => p.Key != "hmac").ToDictionary()));
    }

    [Fact]
    public void AuthorizeUrlCarriesTheAppAndEscapedState()
    {
        var url = new Uri(OAuth().AuthorizeUrl("farm.myshopify.com", "a+b/c"));

        Assert.Equal("farm.myshopify.com", url.Host);
        Assert.Equal("/admin/oauth/authorize", url.AbsolutePath);
        Assert.Contains("client_id=app-client", url.Query, StringComparison.Ordinal);
        Assert.Contains("scope=read_orders%2Cread_products", url.Query, StringComparison.Ordinal);
        Assert.Contains("state=a%2Bb%2Fc", url.Query, StringComparison.Ordinal);
        Assert.Contains("redirect_uri=https%3A%2F%2Fapp.example.com%2F", url.Query, StringComparison.Ordinal);
    }

    [Fact]
    public void WriteScopesCoverTheirReadScopes()
    {
        var oauth = OAuth();

        Assert.Empty(oauth.MissingScopes("read_orders,read_products"));
        Assert.Empty(oauth.MissingScopes("write_orders, read_products"));
        Assert.Equal(["read_orders"], oauth.MissingScopes("read_products"));
        Assert.Equal(["read_orders", "read_products"], oauth.MissingScopes(""));
    }

    [Fact]
    public void IsConfiguredNeedsTheWholeApp()
    {
        Assert.True(OAuth().IsConfigured);
        Assert.False(new ShopifyOAuth(new ConfigurationBuilder().Build()).IsConfigured);
    }
}
