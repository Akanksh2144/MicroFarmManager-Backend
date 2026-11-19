using Npgsql;

namespace MicroFarmManager.Api.Integrations;

/// <summary>
/// Live vs test gateway money. Mode is stamped on the payment link at create time and
/// copied onto payments; it is never re-derived from a later key change.
/// </summary>
public static class GatewayMode
{
    public static bool IsLiveKeyId(string keyId) =>
        keyId.StartsWith("rzp_live_", StringComparison.Ordinal);

    public static bool IsLiveStripeSecret(string secretKey) =>
        secretKey.Contains("_live_", StringComparison.Ordinal);

    public static bool IsTestRazorpayKeyId(string keyId) =>
        keyId.StartsWith("rzp_test_", StringComparison.Ordinal);

    public static bool IsTestStripeSecret(string secretKey) =>
        secretKey.Contains("_test_", StringComparison.Ordinal);

    public static async Task<bool> PaymentsSandboxAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        return await PaymentsSandboxAsync(conn, null, organizationId, cancellationToken);
    }

    public static async Task<bool> PaymentsSandboxAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "select payments_sandbox from public.organizations where id = @id",
            conn,
            tx);
        cmd.Parameters.AddWithValue("id", organizationId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>
    /// Test keys put the farm in payments sandbox so test money counts toward paid status;
    /// live keys take it out. Call inside the connect transaction.
    /// </summary>
    public static async Task SetPaymentsSandboxAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        bool sandbox,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "update public.organizations set payments_sandbox = @sandbox where id = @id",
            conn,
            tx);
        cmd.Parameters.AddWithValue("id", organizationId);
        cmd.Parameters.AddWithValue("sandbox", sandbox);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Cancels open Ops payment links for this provider when the farm switches keys so a
    /// delayed webhook cannot be applied under the wrong connection's mode.
    /// </summary>
    public static async Task CancelOpenLinksAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction? tx,
        Guid organizationId,
        string provider,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("""
            update public.payment_links
            set status = 'cancelled'
            where organization_id = @org_id
              and provider = @provider
              and kind = 'link'
              and status in ('created', 'partially_paid')
            """, conn, tx);
        cmd.Parameters.AddWithValue("org_id", organizationId);
        cmd.Parameters.AddWithValue("provider", provider);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
