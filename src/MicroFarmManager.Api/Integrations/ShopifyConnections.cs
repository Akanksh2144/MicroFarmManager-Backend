using MicroFarmManager.Api.Endpoints;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Integrations;

/// <summary>A connected store, as saved. Its keys are still sealed.</summary>
internal sealed record ShopifyConnection(
    Guid Id,
    Guid OrganizationId,
    string ShopDomain,
    string? ShopName,
    Guid FacilityId,
    bool AutoConfirm,
    string CredentialType,
    string? ClientId,
    byte[]? AccessToken,
    byte[]? ApiSecret,
    byte[]? RefreshToken,
    DateTimeOffset? AccessTokenExpiresAt,
    long[] WebhookIds,
    DateTimeOffset? LastSyncedAt,
    string? LastError,
    string? GrantedScopes,
    string? LocationId,
    string? LocationName,
    string? CustomerDetails,
    DateTimeOffset? ItemsReadAt,
    DateTimeOffset? ConnectedAt,
    DateTimeOffset? StockSharedAt,
    DateTimeOffset? StockPausedAt,
    int StockKeepBack,
    DateTimeOffset? StockLookedAt,
    DateTimeOffset? StockFailingSince,
    string? StockError,
    bool TellWhenSent,
    DateTimeOffset? OrdersLookedAt,
    DateTimeOffset? OrdersFailingSince,
    string? OrdersError)
{
    /// <summary>A brand's orders stay the same as in Shopify. A farm's come in once, and then they're its own.</summary>
    public bool Follows => LocationId is not null;

    public StorefrontConnectionTarget Target => new(Id, OrganizationId, FacilityId, AutoConfirm, StorefrontProviders.Shopify, Follows);
}

/// <summary>Everything needed to get a working Admin API token for a stored connection.</summary>
internal sealed record ShopifyTokenSource(
    IShopifyClient Shopify,
    SecretBox Secrets,
    ShopifyAccessTokens Tokens,
    ShopifyOAuth OAuth,
    NpgsqlDataSource DataSource);

/// <summary>Finds a brand's connected store and gets it ready to talk to.</summary>
internal static class ShopifyConnections
{
    public static class CredentialTypes
    {
        public const string OAuth = "oauth";
        public const string ClientCredentials = "client_credentials";
        public const string CustomAppToken = "custom_app_token";
    }

    public static string TokenContext(Guid organizationId) => $"{organizationId}:shopify:access_token";

    public static string SecretContext(Guid organizationId) => $"{organizationId}:shopify:api_secret";

    public static string RefreshContext(Guid organizationId) => $"{organizationId}:shopify:refresh_token";

    public static Task<ShopifyConnection?> LoadByOrganizationAsync(NpgsqlDataSource dataSource, Guid organizationId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "organization_id = @key and provider = 'shopify' and disconnected_at is null", organizationId, cancellationToken);

    public static Task<ShopifyConnection?> LoadByIdAsync(NpgsqlDataSource dataSource, Guid connectionId, CancellationToken cancellationToken) =>
        LoadAsync(dataSource, "id = @key and provider = 'shopify' and disconnected_at is null", connectionId, cancellationToken);

    private static async Task<ShopifyConnection?> LoadAsync(NpgsqlDataSource dataSource, string where, Guid key, CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            select id, organization_id, shop_domain, shop_name, facility_id, auto_confirm, credential_type, client_id,
                   access_token_ciphertext, api_secret_ciphertext, refresh_token_ciphertext, access_token_expires_at,
                   webhook_ids, last_synced_at, last_error, granted_scopes, location_id, location_name, customer_details,
                   items_read_at, connected_at, stock_shared_at, stock_paused_at, stock_keep_back,
                   stock_looked_at, stock_failing_since, stock_error,
                   tell_when_sent, orders_looked_at, orders_failing_since, orders_error
            from public.integration_connections
            where {where}
            """;
        cmd.Parameters.AddWithValue("key", key);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ShopifyConnection(
            reader.GetGuid(0),
            reader.GetGuid(1),
            reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetGuid(4),
            reader.GetBoolean(5),
            reader.GetString(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.IsDBNull(8) ? null : reader.GetFieldValue<byte[]>(8),
            reader.IsDBNull(9) ? null : reader.GetFieldValue<byte[]>(9),
            reader.IsDBNull(10) ? null : reader.GetFieldValue<byte[]>(10),
            reader.IsDBNull(11) ? null : reader.GetFieldValue<DateTimeOffset>(11),
            reader.GetFieldValue<long[]>(12),
            reader.IsDBNull(13) ? null : reader.GetFieldValue<DateTimeOffset>(13),
            reader.IsDBNull(14) ? null : reader.GetString(14),
            reader.IsDBNull(15) ? null : reader.GetString(15),
            reader.IsDBNull(16) ? null : reader.GetString(16),
            reader.IsDBNull(17) ? null : reader.GetString(17),
            reader.IsDBNull(18) ? null : reader.GetString(18),
            reader.IsDBNull(19) ? null : reader.GetFieldValue<DateTimeOffset>(19),
            reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20),
            reader.IsDBNull(21) ? null : reader.GetFieldValue<DateTimeOffset>(21),
            reader.IsDBNull(22) ? null : reader.GetFieldValue<DateTimeOffset>(22),
            reader.GetInt32(23),
            reader.IsDBNull(24) ? null : reader.GetFieldValue<DateTimeOffset>(24),
            reader.IsDBNull(25) ? null : reader.GetFieldValue<DateTimeOffset>(25),
            reader.IsDBNull(26) ? null : reader.GetString(26),
            reader.GetBoolean(27),
            reader.IsDBNull(28) ? null : reader.GetFieldValue<DateTimeOffset>(28),
            reader.IsDBNull(29) ? null : reader.GetFieldValue<DateTimeOffset>(29),
            reader.IsDBNull(30) ? null : reader.GetString(30));
    }

    public static Task<string> AccessTokenAsync(ShopifyTokenSource source, ShopifyConnection connection, CancellationToken cancellationToken)
    {
        var secrets = source.Secrets;
        if (connection.CredentialType == CredentialTypes.ClientCredentials)
        {
            var clientSecret = secrets.Open(connection.ApiSecret!, SecretContext(connection.OrganizationId));
            return source.Tokens.GetAsync(
                source.Shopify, connection.Id, connection.ShopDomain, connection.ClientId!, clientSecret, cancellationToken);
        }

        if (connection.CredentialType == CredentialTypes.OAuth && IsExpiring(connection.AccessTokenExpiresAt))
        {
            return RefreshOAuthTokenAsync(source, connection, cancellationToken);
        }

        return Task.FromResult(secrets.Open(connection.AccessToken!, TokenContext(connection.OrganizationId)));
    }

    private static bool IsExpiring(DateTimeOffset? expiresAt) =>
        expiresAt is { } at && at - TimeSpan.FromMinutes(5) <= DateTimeOffset.UtcNow;

    /// <summary>
    /// Refresh tokens are single use, so the row is locked while refreshing:
    /// a concurrent caller waits, then finds the fresh token already saved.
    /// </summary>
    private static async Task<string> RefreshOAuthTokenAsync(ShopifyTokenSource source, ShopifyConnection connection, CancellationToken cancellationToken)
    {
        var orgId = connection.OrganizationId;
        await using var conn = await source.DataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        byte[] accessToken;
        byte[]? refreshToken;
        DateTimeOffset? expiresAt;
        await using (var select = EndpointHelpers.Sql(conn, tx, """
            select access_token_ciphertext, refresh_token_ciphertext, access_token_expires_at
            from public.integration_connections
            where id = @id and disconnected_at is null
            for update
            """))
        {
            select.Parameters.AddWithValue("id", connection.Id);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new ShopifyApiException("Shopify is no longer connected.");
            }

            accessToken = reader.GetFieldValue<byte[]>(0);
            refreshToken = reader.IsDBNull(1) ? null : reader.GetFieldValue<byte[]>(1);
            expiresAt = reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2);
        }

        if (!IsExpiring(expiresAt))
        {
            return source.Secrets.Open(accessToken, TokenContext(orgId));
        }

        if (refreshToken is null)
        {
            throw new ShopifyApiException("Shopify's access has expired. Disconnect and connect Shopify again.");
        }

        var refreshed = await source.Shopify.RefreshTokenAsync(
            connection.ShopDomain,
            source.OAuth.ClientId ?? throw new ShopifyApiException("Connect with Shopify is not set up on this server."),
            source.OAuth.ClientSecret!,
            source.Secrets.Open(refreshToken, RefreshContext(orgId)),
            cancellationToken);

        await using (var update = EndpointHelpers.Sql(conn, tx, """
            update public.integration_connections
            set access_token_ciphertext = @token,
                refresh_token_ciphertext = coalesce(@refresh, refresh_token_ciphertext),
                access_token_expires_at = @expires_at
            where id = @id and disconnected_at is null
            """))
        {
            update.Parameters.AddWithValue("id", connection.Id);
            update.Parameters.AddWithValue("token", source.Secrets.Seal(refreshed.AccessToken, TokenContext(orgId)));
            update.Parameters.AddTyped("refresh", NpgsqlDbType.Bytea,
                refreshed.RefreshToken is null ? null : source.Secrets.Seal(refreshed.RefreshToken, RefreshContext(orgId)));
            update.Parameters.AddTyped("expires_at", NpgsqlDbType.TimestampTz, refreshed.ExpiresAt);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await tx.CommitAsync(cancellationToken);
        return refreshed.AccessToken;
    }

    public static async Task SetSyncStateAsync(
        NpgsqlDataSource dataSource,
        Guid connectionId,
        DateTimeOffset? syncedAt,
        string? error,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            update public.integration_connections
            set last_synced_at = greatest(last_synced_at, @synced_at), last_error = @error
            where id = @id
            """;
        cmd.Parameters.AddWithValue("id", connectionId);
        cmd.Parameters.AddTyped("synced_at", NpgsqlDbType.TimestampTz, syncedAt);
        cmd.Parameters.AddWithValue("error", (object?)error ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
