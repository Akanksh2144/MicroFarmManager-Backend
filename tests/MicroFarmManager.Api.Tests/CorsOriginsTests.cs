using MicroFarmManager.Api.Security;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class CorsOriginsTests
{
    [Fact]
    public void MissingConfigurationYieldsNoOrigins()
    {
        Assert.Empty(CorsOrigins.Normalize(null));
        Assert.Empty(CorsOrigins.Normalize(["", "  "]));
    }

    [Fact]
    public void TrailingSlashesAndWhitespaceAreRemoved()
    {
        var origins = CorsOrigins.Normalize([" https://app.microfarmmanager.com/ ", "http://localhost:3000"]);

        Assert.Equal(["https://app.microfarmmanager.com", "http://localhost:3000"], origins);
    }

    [Fact]
    public void CommaSeparatedEntriesAreSplitAndDeduplicated()
    {
        var origins = CorsOrigins.Normalize(["https://a.example.com, https://b.example.com", "https://A.example.com"]);

        Assert.Equal(["https://a.example.com", "https://b.example.com"], origins);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("app.example.com")]
    [InlineData("https://app.example.com/dashboard")]
    [InlineData("ftp://app.example.com")]
    public void InvalidEntriesFailFast(string origin)
    {
        Assert.Throws<InvalidOperationException>(() => CorsOrigins.Normalize([origin]));
    }
}
