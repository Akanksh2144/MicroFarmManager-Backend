using System.Diagnostics;
using System.Text.Json;
using MicroFarmManager.Api.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class ApiExceptionHandlerTests
{
    private static async Task<(int Status, JsonElement Body)> HandleAsync(Exception exception, Action<HttpContext>? setup = null)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
            TraceIdentifier = "request-7",
        };
        context.Request.Method = "POST";
        context.Request.Path = "/api/v1/orders";
        context.Response.Body = new MemoryStream();
        setup?.Invoke(context);

        var handled = await new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance)
            .TryHandleAsync(context, exception, CancellationToken.None);

        Assert.True(handled);
        context.Response.Body.Position = 0;
        var text = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return (context.Response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task AnUnexpectedFaultIsAGeneric500WithTheTraceIdAndNoInternals()
    {
        using var activity = new Activity("test").SetIdFormat(ActivityIdFormat.W3C).Start();

        var (status, body) = await HandleAsync(
            new InvalidOperationException("relation \"public.sales_orders\" does not exist at db.internal:5432"));

        Assert.Equal(500, status);
        Assert.Equal("Something went wrong", body.GetProperty("title").GetString());
        Assert.Equal(activity.TraceId.ToHexString(), body.GetProperty("traceId").GetString());
        Assert.DoesNotContain("sales_orders", body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("db.internal", body.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutATraceTheRequestIdIsTheReference()
    {
        Activity.Current = null;

        var (_, body) = await HandleAsync(new InvalidOperationException("boom"));

        Assert.Equal("request-7", body.GetProperty("traceId").GetString());
    }

    [Fact]
    public async Task AConcurrentEditIsA409NotA500()
    {
        var (status, body) = await HandleAsync(new DbUpdateConcurrencyException("row changed"));

        Assert.Equal(409, status);
        Assert.False(body.TryGetProperty("traceId", out _));
    }

    [Fact]
    public async Task AClientThatHungUpGetsNoAnswer()
    {
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        var (status, _) = await HandleAsync(new OperationCanceledException(), context => context.RequestAborted = aborted.Token);

        Assert.Equal(499, status);
    }
}
