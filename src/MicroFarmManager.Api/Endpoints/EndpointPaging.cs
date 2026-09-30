namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Capped lists that still return a bare array fetch one row past the cap;
/// when that row exists it is dropped and <c>X-Truncated: true</c> tells the
/// client there is more than it received.
/// </summary>
internal static class EndpointPaging
{
    public const string TruncatedHeader = "X-Truncated";

    public static List<T> Truncate<T>(HttpContext http, List<T> rows, int limit)
    {
        if (rows.Count <= limit)
        {
            return rows;
        }

        http.Response.Headers[TruncatedHeader] = "true";
        return rows.GetRange(0, limit);
    }

    public static void MarkTruncated(HttpContext http) => http.Response.Headers[TruncatedHeader] = "true";
}
