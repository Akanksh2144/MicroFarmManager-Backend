using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class BuyerConnectTests
{
    [Theory]
    [InlineData("PA2ZSTM3", "PA2Z-STM3")]
    [InlineData("ABC", "ABC")]
    public void DisplaySplitsEightCharacterCodes(string code, string expected) =>
        Assert.Equal(expected, BuyerConnectEndpoints.Display(code));

    [Fact]
    public void ShareUrlUsesTheFarmPathOnThePublicUrl()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:PublicUrl"] = "https://www.microfarmmanager.com/" })
            .Build();

        Assert.Equal("https://www.microfarmmanager.com/f/PA2ZSTM3", BuyerConnectEndpoints.ShareUrl(configuration, "PA2ZSTM3"));
    }

    [Fact]
    public void ShareUrlFallsBackToTheAppUrl() =>
        Assert.Equal(
            $"{ReferralEndpoints.DefaultAppUrl}/f/PA2ZSTM3",
            BuyerConnectEndpoints.ShareUrl(new ConfigurationBuilder().Build(), "PA2ZSTM3"));

    [Theory]
    [InlineData("GET", "/api/v1/buyer-connect/lookup/PA2ZSTM3", true)]
    [InlineData("GET", "/api/v1/buyer-connect", false)]
    [InlineData("POST", "/api/v1/buyer-connect/rotate", false)]
    [InlineData("POST", "/api/v1/buyer-connect/lookup/PA2ZSTM3", false)]
    [InlineData("GET", "/api/v1/buyer-connect/requests", false)]
    [InlineData("GET", "/api/v1/buyer/connections", true)]
    [InlineData("POST", "/api/v1/buyer/connections", true)]
    [InlineData("DELETE", "/api/v1/buyer/connections/5f0c2a59-7d7a-4d43-a5a4-0f8f1b4a9e10", true)]
    [InlineData("GET", "/api/v1/buyers", false)]
    public void OnlyBuyerRoutesAndTheLookupRunWithoutAFarm(string method, string path, bool expected)
    {
        var request = new DefaultHttpContext { Request = { Method = method, Path = path } }.Request;

        Assert.Equal(expected, TenantResolutionMiddleware.IsPreTenantRequest(request));
    }

    [Fact]
    public void TheDemoNoticeRunsWithoutAFarm()
    {
        var request = new DefaultHttpContext { Request = { Method = "POST", Path = "/api/v1/deliveries/test-notice" } }.Request;

        Assert.True(TenantResolutionMiddleware.IsPreTenantRequest(request));
        Assert.False(TenantResolutionMiddleware.IsPreTenantRequest(
            new DefaultHttpContext { Request = { Method = "GET", Path = "/api/v1/deliveries/test-notice" } }.Request));
    }

    [Theory]
    [InlineData("9848011223", "9848011223")]
    [InlineData("919848011223", "9848011223")]
    [InlineData("+91 98480 11223", "9848011223")]
    [InlineData("09848011223", "9848011223")]
    public void AnIndianMobileBecomesATenDigitNumber(string raw, string number)
    {
        var mobile = DemoDeliveryNotice.IndianMobile(raw);

        Assert.NotNull(mobile);
        Assert.Equal("+91", mobile!.Value.CountryCode);
        Assert.Equal(number, mobile.Value.Number);
    }

    [Theory]
    [InlineData("")]
    [InlineData("NA")]
    [InlineData("12345")]
    [InlineData("5848011223")]
    public void AMissingOrShortNumberIsNotMessaged(string raw) =>
        Assert.Null(DemoDeliveryNotice.IndianMobile(raw));

    [Fact]
    public void TheRoadPathRunsWithoutAFarm()
    {
        var request = new DefaultHttpContext { Request = { Method = "POST", Path = "/api/v1/deliveries/path" } }.Request;

        Assert.True(TenantResolutionMiddleware.IsPreTenantRequest(request));
        Assert.False(TenantResolutionMiddleware.IsPreTenantRequest(
            new DefaultHttpContext { Request = { Method = "GET", Path = "/api/v1/deliveries/path" } }.Request));
    }

    [Theory]
    [InlineData("Restaurant", "restaurant")]
    [InlineData("Café", "restaurant")]
    [InlineData("Cloud kitchen", "restaurant")]
    [InlineData("Retail or grocery", "grocery_retail")]
    [InlineData("Hotel", "caterer_institutional")]
    [InlineData(null, "restaurant")]
    public void TatsoiBusinessTypesMapToCustomerTypes(string? businessType, string expected) =>
        Assert.Equal(expected, BuyerRequestEndpoints.CustomerTypeFor(businessType));
}
