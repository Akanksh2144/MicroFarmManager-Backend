using Microsoft.Extensions.Http.Resilience;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace MicroFarmManager.Api.Hosting;

/// <summary>
/// Resilience for calls to gateways, storefronts, accounting apps and email. Reads (GET, HEAD,
/// OPTIONS) retry twice on network errors, 408, 429 and 5xx; writes are sent once, so a slow
/// gateway can never create a link, charge or email twice. Breakers are kept per host, so one
/// farm's broken WooCommerce store can't pause calls to anyone else's.
/// </summary>
public static class OutboundHttp
{
    private const int Retries = 2;

    public static IHttpClientBuilder WithResilience(this IHttpClientBuilder builder, TimeSpan attemptTimeout)
    {
        builder.ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan);
        builder.AddHttpMessageHandler(() => new PollyErrorTranslator());
        builder.AddStandardResilienceHandler(options =>
        {
            options.AttemptTimeout.Timeout = attemptTimeout;
            options.TotalRequestTimeout.Timeout = attemptTimeout * (Retries + 1) + TimeSpan.FromSeconds(5);
            options.Retry.MaxRetryAttempts = Retries;
            options.Retry.Delay = TimeSpan.FromSeconds(1);
            options.Retry.DisableForUnsafeHttpMethods();
            options.CircuitBreaker.SamplingDuration = attemptTimeout * 2 > TimeSpan.FromSeconds(30)
                ? attemptTimeout * 2
                : TimeSpan.FromSeconds(30);
        }).SelectPipelineByAuthority();
        return builder;
    }

    /// <summary>
    /// The clients map HttpRequestException and TaskCanceledException to readable errors;
    /// Polly's own timeout and open-circuit exceptions would otherwise escape as 500s.
    /// </summary>
    internal sealed class PollyErrorTranslator : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutRejectedException exception)
            {
                throw new TaskCanceledException($"{request.RequestUri?.Host} did not answer within {exception.Timeout.TotalSeconds:0} seconds.", exception);
            }
            catch (BrokenCircuitException exception)
            {
                throw new HttpRequestException($"{request.RequestUri?.Host} is failing; calls are paused for a few seconds.", exception);
            }
        }
    }
}
