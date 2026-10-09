using MicroFarmManager.Api.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class PublicAddressTests
{
    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "MicroFarmManager.Api";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Configuration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    [Fact]
    public void ProductionWithoutAPublicAddressRefusesToStart()
    {
        Assert.Throws<InvalidOperationException>(() =>
            PublicAddress.Apply(Configuration(new() { ["AllowedHosts"] = "*" }), new Environment("Production")));
        Assert.Throws<InvalidOperationException>(() =>
            PublicAddress.Apply(Configuration(new() { [PublicAddress.BaseUrlKey] = "api.example.com" }), new Environment("Production")));
    }

    [Fact]
    public void AllowedHostsComeFromThePublicAddressAndRailway()
    {
        var configuration = Configuration(new()
        {
            [PublicAddress.BaseUrlKey] = "https://API.example.com/",
            ["AllowedHosts"] = "*",
            ["RAILWAY_PUBLIC_DOMAIN"] = "app-production.up.railway.app",
            ["RAILWAY_PRIVATE_DOMAIN"] = "app.railway.internal",
        });

        PublicAddress.Apply(configuration, new Environment("Production"));

        Assert.Equal(
            "api.example.com;app-production.up.railway.app;app.railway.internal;healthcheck.railway.app;localhost",
            configuration["AllowedHosts"]);
    }

    [Fact]
    public void ExplicitAllowedHostsAndDevelopmentAreLeftAlone()
    {
        var explicitHosts = Configuration(new()
        {
            [PublicAddress.BaseUrlKey] = "https://api.example.com",
            ["AllowedHosts"] = "api.example.com",
        });
        PublicAddress.Apply(explicitHosts, new Environment("Production"));
        Assert.Equal("api.example.com", explicitHosts["AllowedHosts"]);

        var development = Configuration(new() { ["AllowedHosts"] = "*" });
        PublicAddress.Apply(development, new Environment("Development"));
        Assert.Equal("*", development["AllowedHosts"]);
    }
}
