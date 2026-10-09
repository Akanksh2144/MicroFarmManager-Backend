using System.Net;
using MicroFarmManager.Api.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Polly.Timeout;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OutboundHttpTests
{
    private sealed class CountingHandler(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(respond());
        }
    }

    private sealed class ThrowingHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }

    private static (HttpClient Client, CountingHandler Handler) Build()
    {
        var handler = new CountingHandler(() => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var services = new ServiceCollection();
        services.AddHttpClient("gateway")
            .WithResilience(TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        var client = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("gateway");
        return (client, handler);
    }

    [Fact]
    public async Task ReadsRetryOnServerErrors()
    {
        var (client, handler) = Build();
        using var response = await client.GetAsync(new Uri("https://api.gateway.test/links/1"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task WritesAreSentOnce()
    {
        var (client, handler) = Build();
        using var response = await client.PostAsync(new Uri("https://api.gateway.test/links"), new StringContent("{}"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task PollyTimeoutsSurfaceAsHttpClientTimeouts()
    {
        using var invoker = new HttpMessageInvoker(new OutboundHttp.PollyErrorTranslator
        {
            InnerHandler = new ThrowingHandler(new TimeoutRejectedException(TimeSpan.FromSeconds(20))),
        });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.gateway.test/");
        var exception = await Assert.ThrowsAsync<TaskCanceledException>(() => invoker.SendAsync(request, CancellationToken.None));
        Assert.Contains("api.gateway.test", exception.Message, StringComparison.Ordinal);
    }
}
