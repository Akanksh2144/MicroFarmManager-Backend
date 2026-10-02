using MicroFarmManager.Api.Mcp;
using MicroFarmManager.Api.Security;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class McpTokenTests
{
    [Fact]
    public void GeneratedTokensAreWellFormedUniqueAndHashedToThirtyTwoBytes()
    {
        var first = McpTokens.Generate();
        var second = McpTokens.Generate();

        Assert.StartsWith("mfm_ro_", first, StringComparison.Ordinal);
        Assert.Equal(39, first.Length);
        Assert.True(McpTokens.IsWellFormed(first));
        Assert.NotEqual(first, second);
        Assert.Equal(32, McpTokens.Hash(first).Length);
        Assert.Equal(McpTokens.Hash(first), McpTokens.Hash(first));
        Assert.NotEqual(McpTokens.Hash(first), McpTokens.Hash(second));
        Assert.Equal(first[..11], McpTokens.DisplayPrefix(first));
    }

    [Theory]
    [InlineData("mfm_ro_short")]
    [InlineData("mfm_rw_abcdefghijklmnopqrstuvwxyz012345")]
    [InlineData("mfm_ro_abcdefghijklmnopqrstuvwxyz01234-")]
    public void MalformedTokensAreRejected(string token) => Assert.False(McpTokens.IsWellFormed(token));

    [Theory]
    [InlineData("Bearer mfm_ro_abc", "mfm_ro_abc")]
    [InlineData("bearer  mfm_ro_abc ", "mfm_ro_abc")]
    [InlineData("Bearer eyJhbGciOi.payload.sig", null)]
    [InlineData("Basic mfm_ro_abc", null)]
    [InlineData("", null)]
    public void OnlyBearerMcpTokensAreReadFromTheHeader(string header, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = header;
        Assert.Equal(expected, McpTokens.FromHeader(context.Request));
    }

    [Fact]
    public void ToolArgumentsAreParsedAndBounded()
    {
        var today = new DateOnly(2026, 10, 3);
        Assert.Equal((today, today.AddDays(14)), McpArgs.Range(null, null, today, today.AddDays(14)));
        Assert.Equal((new DateOnly(2026, 9, 1), today.AddDays(14)), McpArgs.Range("2026-09-01", null, today, today.AddDays(14)));
        Assert.Equal((new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1)), McpArgs.Range("2026-11-01", null, today, today.AddDays(14)));
        Assert.Throws<McpException>(() => McpArgs.Range("03/10/2026", null, today, today));
        Assert.Throws<McpException>(() => McpArgs.Range("2026-10-05", "2026-10-04", today, today));
        Assert.Throws<McpException>(() => McpArgs.Range("2025-01-01", "2026-10-03", today, today));

        Assert.Equal(50, McpArgs.Limit(null));
        Assert.Equal(200, McpArgs.Limit(5000));
        Assert.Equal(1, McpArgs.Limit(0));
        Assert.Equal(@"%50\% off\_x%", McpArgs.Like(" 50% off_x "));
        Assert.Null(McpArgs.Like("  "));
        Assert.Equal("confirmed", McpArgs.OneOf("Confirmed", "status", OrderTools.OrderStatuses));
        Assert.Throws<McpException>(() => McpArgs.OneOf("shipped", "status", OrderTools.OrderStatuses));
    }
}
