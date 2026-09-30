using MicroFarmManager.Api.Endpoints;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class CodeFormatTests
{
    [Theory]
    [InlineData("SKU-SUN-200G", "sku-sun-200g")]
    [InlineData("  Cust 001 ", "cust-001")]
    [InlineData("SO/2026//A1", "so-2026-a1")]
    [InlineData("--Edge--", "edge")]
    public void ToCodeProducesSchemaFormat(string input, string expected)
    {
        var code = EndpointHelpers.ToCode(input);

        Assert.Equal(expected, code);
        Assert.True(EndpointHelpers.IsValidCode(code));
    }

    [Fact]
    public void ToCodeTruncatesToFiftyCharacters()
    {
        var code = EndpointHelpers.ToCode(new string('a', 80));

        Assert.Equal(50, code.Length);
        Assert.True(EndpointHelpers.IsValidCode(code));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("UPPER")]
    [InlineData("has space")]
    [InlineData("")]
    public void IsValidCodeRejectsOffSchemaValues(string code) =>
        Assert.False(EndpointHelpers.IsValidCode(code));

    [Theory]
    [InlineData("B-20261001-A1B2", 4, "A1B2")]
    [InlineData("B1", 4, "B1")]
    public void TailNeverThrowsOnShortValues(string value, int length, string expected) =>
        Assert.Equal(expected, EndpointHelpers.Tail(value, length));
}
