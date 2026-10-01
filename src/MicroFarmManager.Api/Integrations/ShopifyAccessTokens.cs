using System.Collections.Concurrent;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Client-credentials tokens last about a day; they live only in this process's
/// memory and are requested again when close to expiry or after a restart.
/// </summary>
public sealed class ShopifyAccessTokens
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<Guid, (string ClientId, ShopifyAccessToken Token)> _tokens = new();

    public async Task<string> GetAsync(
        IShopifyClient shopify,
        Guid connectionId,
        string shopDomain,
        string clientId,
        string clientSecret,
        CancellationToken cancellationToken)
    {
        if (_tokens.TryGetValue(connectionId, out var cached)
            && cached.ClientId == clientId
            && cached.Token.ExpiresAt - RefreshMargin > DateTimeOffset.UtcNow)
        {
            return cached.Token.Token;
        }

        var token = await shopify.RequestAccessTokenAsync(shopDomain, clientId, clientSecret, cancellationToken);
        _tokens[connectionId] = (clientId, token);
        return token.Token;
    }

    public void Forget(Guid connectionId) => _tokens.TryRemove(connectionId, out _);
}
