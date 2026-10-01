using MicroFarmManager.Infrastructure;
using Npgsql;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class PostgresConnectionStringTests
{
    [Fact]
    public void UriKeepsQueryParametersAndAppliesProductionDefaults()
    {
        var resolved = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Resolve(
            "postgresql://mfm_api.ref:p%40ss@aws-0-ap-south-1.pooler.supabase.com:5432/postgres?application_name=mfm-api&pgbouncer=true",
            isDevelopment: false));

        Assert.Equal("mfm_api.ref", resolved.Username);
        Assert.Equal("p@ss", resolved.Password);
        Assert.Equal("mfm-api", resolved.ApplicationName);
        Assert.Equal(7, resolved.MaxPoolSize);
        Assert.Equal(30, resolved.KeepAlive);
        Assert.Equal(60, resolved.ConnectionIdleLifetime);
        Assert.Equal(30, resolved.CommandTimeout);
        Assert.Equal(SslMode.Require, resolved.SslMode);
        Assert.Equal(GssEncryptionMode.Disable, resolved.GssEncryptionMode);
    }

    [Fact]
    public void ExplicitSettingsWin()
    {
        var resolved = new NpgsqlConnectionStringBuilder(PostgresConnectionString.Resolve(
            "Host=db.example.com;Port=5432;Database=postgres;Username=mfm_api;Password=x;Maximum Pool Size=8;Connection Idle Lifetime=120;SSL Mode=VerifyFull",
            isDevelopment: false));

        Assert.Equal(8, resolved.MaxPoolSize);
        Assert.Equal(120, resolved.ConnectionIdleLifetime);
        Assert.Equal(SslMode.VerifyFull, resolved.SslMode);
    }

    [Theory]
    [InlineData("postgresql://mfm_api.ref:x@aws-0-ap-south-1.pooler.supabase.com:6543/postgres")]
    [InlineData("Host=aws-0-ap-south-1.pooler.supabase.com;Port=6543;Database=postgres;Username=mfm_api.ref;Password=x")]
    public void TransactionPoolerIsRejected(string connectionString)
    {
        Assert.Throws<InvalidOperationException>(() => PostgresConnectionString.Resolve(connectionString, isDevelopment: false));
    }
}
