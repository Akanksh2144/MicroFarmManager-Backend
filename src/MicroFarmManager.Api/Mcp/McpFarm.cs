using System.Globalization;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using ModelContextProtocol;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Mcp;

/// <summary>
/// What every MCP tool needs: the caller's farm, their permissions and facility scope,
/// and queries that run in a read-only transaction. The API's database role bypasses
/// RLS, so each query filters by organization and facility itself.
/// </summary>
public sealed class McpFarm(
    IPermissionChecker permissions,
    ITenantContext tenant,
    NpgsqlDataSource dataSource,
    MicroFarmDbContext db)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxRangeDays = 366;

    private static readonly TimeSpan StatementTimeout = TimeSpan.FromSeconds(10);

    public Guid OrganizationId => tenant.FarmId.Value;

    public MicroFarmDbContext Db => db;

    public IPermissionChecker Permissions => permissions;

    public async Task RequireAsync(string area, IReadOnlyCollection<string> anyOf, CancellationToken cancellationToken)
    {
        if (!await permissions.HasAnyPermissionAsync(anyOf, cancellationToken))
        {
            throw new McpException(
                $"Your role in this farm can't see {area}. An owner can give access in Settings > Team (needs one of: {string.Join(", ", anyOf)}).");
        }
    }

    public Task<bool> HasModuleAsync(string moduleCode, CancellationToken cancellationToken) =>
        permissions.IsModuleEnabledAsync(moduleCode, cancellationToken);

    public async Task RequireModuleAsync(string moduleCode, CancellationToken cancellationToken)
    {
        if (!await HasModuleAsync(moduleCode, cancellationToken))
        {
            throw new McpException("This part of the product is switched off for this brand.");
        }
    }

    public Task<bool> CanAsync(IReadOnlyCollection<string> anyOf, CancellationToken cancellationToken) =>
        permissions.HasAnyPermissionAsync(anyOf, cancellationToken);

    public Task<FacilityAccessScope> ScopeAsync(CancellationToken cancellationToken) =>
        FacilityAccess.GetScopeAsync(permissions, cancellationToken);

    public Task<DateOnly> TodayAsync(CancellationToken cancellationToken) =>
        FarmCalendar.TodayAsync(db, null, cancellationToken);

    /// <summary>
    /// Runs one query in a read-only transaction with a statement timeout. Every query
    /// gets @org, @all_facilities and @facilities bound for the caller.
    /// </summary>
    public async Task<List<T>> QueryAsync<T>(
        string sql,
        Action<NpgsqlParameterCollection> bind,
        Func<NpgsqlDataReader, T> map,
        CancellationToken cancellationToken)
    {
        var scope = await ScopeAsync(cancellationToken);
        await using var conn = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await using (var setup = conn.CreateCommand())
        {
            setup.Transaction = tx;
            setup.CommandText = string.Create(
                CultureInfo.InvariantCulture,
                $"set transaction read only; set local statement_timeout = {(int)StatementTimeout.TotalMilliseconds}");
            await setup.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("org", NpgsqlDbType.Uuid, OrganizationId);
        cmd.Parameters.AddWithValue("all_facilities", NpgsqlDbType.Boolean, scope.AllFacilities);
        cmd.Parameters.AddWithValue("facilities", NpgsqlDbType.Array | NpgsqlDbType.Uuid, scope.FacilityIds);
        bind(cmd.Parameters);

        var rows = new List<T>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(map(reader));
            }
        }

        await tx.RollbackAsync(cancellationToken);
        return rows;
    }

    /// <summary>SQL condition limiting <paramref name="column"/> to the caller's facilities.</summary>
    public static string InScope(string column) => $"(@all_facilities or {column} = any(@facilities))";
}

/// <summary>Parses and bounds tool arguments, with messages an assistant can act on.</summary>
public static class McpArgs
{
    public static DateOnly? Date(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new McpException($"{name} must be a date like 2026-10-03.");
    }

    public static (DateOnly From, DateOnly To) Range(string? from, string? to, DateOnly defaultFrom, DateOnly defaultTo)
    {
        var start = Date(from, "from");
        var end = Date(to, "to");
        var lower = start ?? (end is { } e && e < defaultFrom ? e : defaultFrom);
        var upper = end ?? (start is { } s && s > defaultTo ? s : defaultTo);
        if (lower > upper)
        {
            throw new McpException("from must be on or before to.");
        }

        if (upper.DayNumber - lower.DayNumber > McpFarm.MaxRangeDays)
        {
            throw new McpException($"Ask for at most {McpFarm.MaxRangeDays} days at a time.");
        }

        return (lower, upper);
    }

    public static int Limit(int? limit) => Math.Clamp(limit ?? McpFarm.DefaultLimit, 1, McpFarm.MaxLimit);

    public static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A case-insensitive substring pattern for ILIKE, with wildcards escaped.</summary>
    public static string? Like(string? value) => Text(value) is { } text
        ? "%" + text.Replace(@"\", @"\\", StringComparison.Ordinal).Replace("%", @"\%", StringComparison.Ordinal).Replace("_", @"\_", StringComparison.Ordinal) + "%"
        : null;

    public static string? OneOf(string? value, string name, IReadOnlyCollection<string> allowed)
    {
        var text = Text(value)?.ToLowerInvariant();
        return text is null || allowed.Contains(text)
            ? text
            : throw new McpException($"{name} must be one of: {string.Join(", ", allowed)}.");
    }
}

public static class McpReader
{
    public static string? Str(this NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetString(i);

    public static decimal? Dec(this NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetDecimal(i);

    public static int? Int(this NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : Convert.ToInt32(reader.GetValue(i), CultureInfo.InvariantCulture);

    public static DateOnly? Day(this NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateOnly>(i);

    public static DateTimeOffset? Time(this NpgsqlDataReader reader, int i) => reader.IsDBNull(i) ? null : reader.GetFieldValue<DateTimeOffset>(i);
}
