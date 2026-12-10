using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>
/// The database these tests run against: a local Supabase stack rebuilt from
/// the schema repo's migrations (see the integration job in ci.yml). Fixtures
/// seed as the postgres superuser; the API under test connects as
/// <see cref="ApiConnectionString"/> (the mfm_api role in CI, like production)
/// so missing grants fail here.
/// </summary>
public static class IntegrationDatabase
{
    public const string EnvironmentVariable = "INTEGRATION_DATABASE_URL";
    public const string ApiEnvironmentVariable = "INTEGRATION_API_DATABASE_URL";

    public static string? ConnectionString { get; } = Environment.GetEnvironmentVariable(EnvironmentVariable);

    public static string? ApiConnectionString { get; } =
        Environment.GetEnvironmentVariable(ApiEnvironmentVariable) is { Length: > 0 } api ? api : ConnectionString;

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

    /// <summary>A login made with an SMS code: the phone is confirmed, there is no email.</summary>
    public static async Task<Guid> CreatePhoneAuthUserAsync(string e164Phone)
    {
        var userId = Guid.NewGuid();
        await using var command = AdminDataSource.Value.CreateCommand("""
            insert into auth.users (
                instance_id, id, aud, role, phone, encrypted_password, phone_confirmed_at,
                raw_app_meta_data, raw_user_meta_data, created_at, updated_at)
            values (
                '00000000-0000-0000-0000-000000000000', @id, 'authenticated', 'authenticated', @phone, '', now(),
                '{"provider":"phone","providers":["phone"]}', '{}', now(), now());
            """);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, userId);
        command.Parameters.AddWithValue("phone", NpgsqlDbType.Text, e164Phone.TrimStart('+'));
        await command.ExecuteNonQueryAsync();
        return userId;
    }

    /// <summary>Seeds rows the API has no endpoint for.</summary>
    public static async Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = AdminDataSource.Value.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync();
    }

    /// <summary>A connection of the test's own, e.g. to hold a lock the way another API instance would.</summary>
    public static ValueTask<NpgsqlConnection> OpenAsync() => AdminDataSource.Value.OpenConnectionAsync();

    /// <summary>Reads a single value for asserting on rows the API does not expose.</summary>
    public static async Task<T> ScalarAsync<T>(string sql, Guid id)
    {
        await using var command = AdminDataSource.Value.CreateCommand(sql);
        command.Parameters.AddWithValue("id", NpgsqlDbType.Uuid, id);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>Reads a single value with named parameters.</summary>
    public static async Task<T> ScalarAsync<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = AdminDataSource.Value.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return (T)(await command.ExecuteScalarAsync())!;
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
