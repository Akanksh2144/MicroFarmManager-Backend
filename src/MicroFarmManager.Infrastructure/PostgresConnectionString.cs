using Npgsql;

namespace MicroFarmManager.Infrastructure;

public static class PostgresConnectionString
{
    private const string LocalDevelopment = "Host=localhost;Port=5432;Database=microfarm;Username=microfarm;Password=microfarm";
    private const int SupavisorTransactionPort = 6543;

    /// <summary>
    /// Resolves the database connection from <c>ConnectionStrings:Postgres</c>, then the
    /// <c>DATABASE_URL</c> / <c>POSTGRES_URL</c> environment variables (URI form accepted).
    /// Only development falls back to a local database; elsewhere a missing value fails startup.
    /// Pool size, keepalive and SSL get production defaults unless the connection string sets them.
    /// </summary>
    public static string Resolve(string? configured, bool isDevelopment)
    {
        var value = FirstNonEmpty(
            configured,
            Environment.GetEnvironmentVariable("DATABASE_URL"),
            Environment.GetEnvironmentVariable("POSTGRES_URL"));

        if (value is null)
        {
            return isDevelopment
                ? LocalDevelopment
                : throw new InvalidOperationException(
                    "No database connection configured. Set ConnectionStrings__Postgres or DATABASE_URL.");
        }

        var builder = IsUri(value) ? FromUri(value) : new NpgsqlConnectionStringBuilder(value);
        var defaults = new NpgsqlConnectionStringBuilder();

        // Caller identity is set per session (request.jwt.claim.sub) and realtime uses LISTEN;
        // both break when a transaction-mode pooler hands the session to another client.
        if (builder.Port == SupavisorTransactionPort && builder.Host?.Contains("pooler.supabase.com", StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new InvalidOperationException(
                "The Supabase transaction pooler (port 6543) is not supported. Use the session pooler (port 5432) or a direct connection.");
        }

        // Two instances overlap during a deploy; both must fit the session pooler's pool
        // (15 on small Supabase plans) and the mfm_api role's 40-connection limit.
        // One connection per instance is held by the realtime LISTEN loop.
        if (builder.MaxPoolSize == defaults.MaxPoolSize)
        {
            builder.MaxPoolSize = 7;
        }
        if (builder.KeepAlive == defaults.KeepAlive)
        {
            builder.KeepAlive = 30;
        }
        // Hands idle connections back to the pooler instead of holding its slots for 5 minutes.
        if (builder.ConnectionIdleLifetime == defaults.ConnectionIdleLifetime)
        {
            builder.ConnectionIdleLifetime = 60;
        }
        // Probing GSS encryption loads libgssapi_krb5, which the runtime image does not ship.
        if (builder.GssEncryptionMode == defaults.GssEncryptionMode)
        {
            builder.GssEncryptionMode = GssEncryptionMode.Disable;
        }
        if (!isDevelopment && builder.SslMode == defaults.SslMode && !IsLoopback(builder.Host))
        {
            builder.SslMode = SslMode.Require;
        }

        return builder.ConnectionString;
    }

    private static bool IsLoopback(string? host) =>
        host is "localhost" or "127.0.0.1" or "::1";

    private static bool IsUri(string value) =>
        value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) ||
        value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase);

    private static NpgsqlConnectionStringBuilder FromUri(string value)
    {
        var uri = new Uri(value);
        var userInfo = uri.UserInfo.Split(':', 2);
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host,
            Port = uri.Port > 0 ? uri.Port : 5432,
            Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
            Username = userInfo.Length > 0 ? Uri.UnescapeDataString(userInfo[0]) : "postgres",
            Password = userInfo.Length > 1 ? Uri.UnescapeDataString(userInfo[1]) : "",
            SslMode = SslMode.Require,
        };

        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            var key = Uri.UnescapeDataString(parts[0]);
            var setting = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
            var npgsqlKey = key.ToLowerInvariant() switch
            {
                "sslmode" => "SSL Mode",
                "connect_timeout" => "Timeout",
                "application_name" => "Application Name",
                "options" => "Options",
                _ => key,
            };

            try
            {
                builder[npgsqlKey] = setting;
            }
            catch (ArgumentException)
            {
                // libpq/Prisma-only parameters such as pgbouncer=true have no Npgsql equivalent.
            }
        }

        return builder;
    }

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
}
