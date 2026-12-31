namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Order numbers from public.next_order_number, e.g. t261008-k4m: the channel letter (f farm,
/// h Shiso, s Shopify, w WooCommerce), the year, month and day in the farm's time zone, and
/// three random characters without vowels. Numbers already used by the farm are drawn again.
/// Responses send them upper-case (T261008-K4M).
/// </summary>
public static class OrderNumbers
{
    public const string Farm = "so";
    public const string Shopify = "shopify";
    public const string WooCommerce = "woo";
    public const string Shiso = "shiso";
    public const string Branded = "branded";
}
