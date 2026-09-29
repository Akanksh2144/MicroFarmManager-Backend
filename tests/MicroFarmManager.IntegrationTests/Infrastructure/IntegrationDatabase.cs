using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// The database these tests run against: a local Supabase stack rebuilt from
/// the schema repo's migrations (see the integration job in ci.yml). The tests
/// connect as the postgres superuser, the same way the deployed API does.
/// </summary>
public static class IntegrationDatabase
{
    public const string EnvironmentVariable = "INTEGRATION_DATABASE_URL";

    public static string? ConnectionString { get; } = Environment.GetEnvironmentVariable(EnvironmentVariable);

    public static bool IsConfigured => !string.IsNullOrWhiteSpace(ConnectionString);

    private static readonly Lazy<NpgsqlDataSource> AdminDataSource = new(() => NpgsqlDataSource.Create(ConnectionString!));

    /// <summary>
    /// Creates a confirmed Supabase Auth user. Sign-up itself belongs to
    /// Supabase Auth, not this API, so tests start from an existing identity.
    /// </summary>
    public static async Task<Guid> CreateAuthUserAsync(string email)
    {
        var userId = Guid.NewGuid();
        await using var command = AdminDataSource.Value.CreateCommand("""
            insert into auth.users (
                instance_id, id, aud, role, email, encrypted_password, email_confirmed_at,
                raw_app_meta_data, raw_user_meta_data, created_at, updated_at)
            values (
                '00000000-0000-0000-0000-000000000000', @id, 'authenticated', 'authenticated', @email, '', now(),
                '{"provider":"email","providers":["email"]}', '{}', now(), now());
            """);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, userId);
        command.Parameters.AddWithValue("email", NpgsqlDbType.Text, email);
        await command.ExecuteNonQueryAsync();
        return userId;
    }

    /// <summary>
    /// The API has no product endpoints yet, so orders and packaged stock
    /// reference products inserted here.
    /// </summary>
    public static async Task<Guid> CreateProductAsync(Guid organizationId, Guid cropVarietyId, string name, decimal unitPrice)
    {
        await using var command = AdminDataSource.Value.CreateCommand("""
            insert into public.products (organization_id, name, sku, currency, product_type, crop_variety_id, unit_price)
            values (@org_id, @name, @sku, 'INR', 'single_variety_cut', @variety_id, @unit_price)
            returning id;
            """);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        command.Parameters.AddWithValue("name", NpgsqlDbType.Text, name);
        command.Parameters.AddWithValue("sku", NpgsqlDbType.Text, $"p-{Guid.NewGuid():N}"[..20]);
        command.Parameters.AddWithValue("variety_id", NpgsqlDbType.Uuid, cropVarietyId);
        command.Parameters.AddWithValue("unit_price", NpgsqlDbType.Numeric, unitPrice);
        return (Guid)(await command.ExecuteScalarAsync())!;
    }
}

/// <summary>A fact that is skipped when no integration database is configured.</summary>
public sealed class IntegrationFactAttribute : FactAttribute
{
    public IntegrationFactAttribute()
    {
        if (!IntegrationDatabase.IsConfigured)
        {
            Skip = $"{IntegrationDatabase.EnvironmentVariable} is not set.";
        }
    }
}

/// <summary>A theory that is skipped when no integration database is configured.</summary>
public sealed class IntegrationTheoryAttribute : TheoryAttribute
{
    public IntegrationTheoryAttribute()
    {
        if (!IntegrationDatabase.IsConfigured)
        {
            Skip = $"{IntegrationDatabase.EnvironmentVariable} is not set.";
        }
    }
}
