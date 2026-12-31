using MicroFarmManager.Api.Integrations;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OffersReplyTests
{
    [Theory]
    [InlineData("STOP", false)]
    [InlineData(" stop ", false)]
    [InlineData("Unsubscribe", false)]
    [InlineData("start", true)]
    [InlineData("UNSTOP", true)]
    [InlineData("Please stop by at 5", null)]
    [InlineData("2 honey", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Only_the_exact_words_change_offers(string? text, bool? wants) =>
        Assert.Equal(wants, WhatsAppInbox.OffersReply(text));
}
