using System.Collections.Concurrent;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// The stock of one pretend Shopify store, at its main location. It keeps to Shopify's rules: a code counts once, one bad
/// item refuses them all, and its own customers can't buy below 0. Answers are written the way Shopify writes them.
/// </summary>
public sealed class FakeShopifyStock
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, int> _counts = [];
    private readonly Dictionary<string, string> _variants = [];
    private readonly Dictionary<Guid, (string Asked, JsonElement Answer)> _codes = [];
    private readonly HashSet<string> _uncounted = [];
    private readonly HashSet<string> _sellsAtZero = [];

    /// <summary>It doesn't answer at all, and nothing happens there.</summary>
    public bool IsDown { get; set; }

    /// <summary>It does what it's asked, and the answer never arrives.</summary>
    public bool LosesAnswers { get; set; }

    /// <summary>It does what it's asked at once, and takes this long to say so.</summary>
    public TimeSpan Delay { get; set; }

    /// <summary>How many changes reached it, without the repeated ones.</summary>
    public int Changes { get; private set; }

    public int this[string variantId]
    {
        get
        {
            lock (_gate)
            {
                return _counts[variantId];
            }
        }
        set
        {
            lock (_gate)
            {
                _counts[variantId] = value;
            }
        }
    }

    public void DoesNotCount(string variantId) => _uncounted.Add(variantId);

    public void KeepsSelling(string variantId) => _sellsAtZero.Add(variantId);

    /// <summary>A customer there pays. False when it has run out.</summary>
    public bool Sell(string variantId, int units = 1)
    {
        lock (_gate)
        {
            if (_counts[variantId] < units)
            {
                return false;
            }

            _counts[variantId] -= units;
            return true;
        }
    }

    internal async Task<ShopifyStockResult> ChangeAsync(
        Guid code, string locationId, string reason, IReadOnlyList<ShopifyStockChange> changes, CancellationToken cancellationToken)
    {
        ThrowIfDown();
        var asked = JsonSerializer.Serialize(ShopifyStockApi.ChangeVariables(code, locationId, reason, changes));
        JsonElement answer;
        lock (_gate)
        {
            if (_codes.TryGetValue(code, out var before))
            {
                answer = before.Asked == asked ? before.Answer : Refused("IDEMPOTENCY_KEY_PARAMETER_MISMATCH", ["input"]);
            }
            else
            {
                answer = Change(locationId, changes);
                _codes[code] = (asked, answer);
            }
        }

        await Task.Delay(Delay, cancellationToken);
        return LosesAnswers ? throw new ShopifyApiException("Shopify did not answer in time. Try again.") : ShopifyStockApi.Changed(answer, changes);
    }

    private JsonElement Change(string locationId, IReadOnlyList<ShopifyStockChange> changes)
    {
        for (var i = 0; i < changes.Count; i++)
        {
            if (!_counts.ContainsKey(changes[i].VariantId) || _uncounted.Contains(changes[i].VariantId))
            {
                return Refused("INVALID_INVENTORY_ITEM", ["input", "changes", $"{i}", "inventoryItemId"]);
            }
        }

        Changes++;
        foreach (var change in changes)
        {
            _counts[change.VariantId] += change.Units;
            _variants[change.StockItemId] = change.VariantId;
        }

        return JsonSerializer.SerializeToElement(new
        {
            inventoryAdjustQuantities = new
            {
                inventoryAdjustmentGroup = new
                {
                    changes = changes.Select(change => new
                    {
                        delta = change.Units,
                        quantityAfterChange = _counts[change.VariantId],
                        item = new { id = $"gid://shopify/InventoryItem/{change.StockItemId}", inventoryLevel = (object?)null },
                    }),
                },
                userErrors = Array.Empty<object>(),
            },
        });
    }

    private static JsonElement Refused(string code, string[] field) => JsonSerializer.SerializeToElement(new
    {
        inventoryAdjustQuantities = new
        {
            inventoryAdjustmentGroup = (object?)null,
            userErrors = new[] { new { field, message = "The specified inventory item could not be found.", code } },
        },
    });

    internal IReadOnlyList<ShopifyStockCount> Read(IReadOnlyList<string> variantIds)
    {
        ThrowIfDown();
        lock (_gate)
        {
            return ShopifyStockApi.Counts(JsonSerializer.SerializeToElement(new
            {
                nodes = variantIds.Select(id => !_counts.TryGetValue(id, out var count) && !_uncounted.Contains(id) ? null : (object)new
                {
                    id = $"gid://shopify/ProductVariant/{id}",
                    inventoryPolicy = _sellsAtZero.Contains(id) ? "CONTINUE" : "DENY",
                    inventoryItem = new
                    {
                        id = $"gid://shopify/InventoryItem/8{id}",
                        tracked = !_uncounted.Contains(id),
                        inventoryLevel = new { quantities = new[] { new { quantity = count } } },
                    },
                }),
            }), variantIds);
        }
    }

    internal void ThrowIfDown()
    {
        if (IsDown)
        {
            throw new ShopifyApiException("Shopify did not answer in time. Try again.");
        }
    }
}

public sealed partial class FakeShopifyClient
{
    private readonly ConcurrentDictionary<string, FakeShopifyStock> _stock = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<ShopifyWebhook>> _webhooks = new(StringComparer.OrdinalIgnoreCase);
    private long _webhookId = 42;

    public FakeShopifyStock Stock(string shopDomain) => _stock.GetOrAdd(shopDomain, _ => new());

    /// <summary>What the store tells us about now.</summary>
    public IReadOnlyList<string> Topics(string shopDomain) => [.. _webhooks.GetValueOrDefault(shopDomain, []).Select(webhook => webhook.Topic).Order()];

    public void ForgetWebhooks(string shopDomain) => _webhooks.TryRemove(shopDomain, out _);

    public Task<ShopifyStockResult> ChangeStockAsync(
        string shopDomain, string accessToken, Guid code, string locationId, string reason, IReadOnlyList<ShopifyStockChange> changes,
        CancellationToken cancellationToken) => Stock(shopDomain).ChangeAsync(code, locationId, reason, changes, cancellationToken);

    public Task<IReadOnlyList<ShopifyStockCount>> ReadStockAsync(
        string shopDomain, string accessToken, string locationId, IReadOnlyList<string> variantIds, CancellationToken cancellationToken) =>
        Task.FromResult(Stock(shopDomain).Read(variantIds));

    public Task<IReadOnlyList<ShopifyWebhook>> ListWebhooksAsync(
        string shopDomain, string accessToken, string address, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ShopifyWebhook>>([.. _webhooks.GetValueOrDefault(shopDomain, [])]);

    private readonly HashSet<(string, string)> _refusedTopics = [];

    /// <summary>What this store tells us about.</summary>
    public IReadOnlyList<ShopifyWebhook> Webhooks(string shopDomain) => [.. _webhooks.GetValueOrDefault(shopDomain, [])];

    /// <summary>The store forgets every alert, and won't send this one any more.</summary>
    public void ForgetAlertsAndRefuse(string shopDomain, string topic)
    {
        _webhooks.TryRemove(shopDomain, out _);
        _refusedTopics.Add((shopDomain, topic));
    }

    public Task<long> CreateWebhookAsync(string shopDomain, string accessToken, string topic, string address, CancellationToken cancellationToken)
    {
        if (_refusedTopics.Contains((shopDomain, topic)))
        {
            throw new ShopifyApiException("Shopify doesn't send this to our app.", System.Net.HttpStatusCode.UnprocessableEntity);
        }

        var id = Interlocked.Increment(ref _webhookId);
        _webhooks.GetOrAdd(shopDomain, _ => []).Add(new(id, topic));
        return Task.FromResult(id);
    }

    public Task DeleteWebhookAsync(string shopDomain, string accessToken, long webhookId, CancellationToken cancellationToken)
    {
        _webhooks.GetValueOrDefault(shopDomain)?.RemoveAll(webhook => webhook.Id == webhookId);
        return Task.CompletedTask;
    }
}
