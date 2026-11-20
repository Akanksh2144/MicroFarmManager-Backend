using MicroFarmManager.Api.Messaging;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class BrandedMessagingChannelTests
{
    [Theory]
    [InlineData("push", true)]
    [InlineData("both", true)]
    [InlineData("PUSH", true)]
    [InlineData("whatsapp", false)]
    [InlineData("WhatsApp", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    public void ChannelRequiresBrandedApp_MatchesPushModes(string? channel, bool expected)
    {
        Assert.Equal(expected, BrandedMessaging.ChannelRequiresBrandedApp(channel));
    }
}
