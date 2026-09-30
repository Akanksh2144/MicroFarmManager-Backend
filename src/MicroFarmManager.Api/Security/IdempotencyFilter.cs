using System.Text.Json;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Security;

/// <summary>
/// Honours an optional Idempotency-Key header on writes. The first successful
/// response for a key is stored and replayed for any retry with the same key,
/// so a client that resends after a dropped connection never writes twice.
/// Requests without the header behave exactly as before.
/// </summary>
public static class IdempotencyFilter
{
    public const string HeaderName = "Idempotency-Key";

    // A request that crashed mid-flight leaves an unfinished row; after this
    // long the key may be claimed again.
    private static readonly TimeSpan AbandonedAfter = TimeSpan.FromMinutes(2);

    public static TBuilder WithIdempotency<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            if (!http.Request.Headers.TryGetValue(HeaderName, out var header) || string.IsNullOrWhiteSpace(header))
            {
                return await next(context).ConfigureAwait(false);
            }

            if (!Guid.TryParse(header.ToString(), out var key) || key == Guid.Empty)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [HeaderName] = ["Idempotency-Key must be a non-empty UUID."],
                });
            }

            var tenant = http.RequestServices.GetRequiredService<ITenantContext>();
            var caller = http.RequestServices.GetRequiredService<CallerAccess>();
            if (!tenant.HasFarm || caller.UserId is not { } userId)
            {
                return await next(context).ConfigureAwait(false);
            }

            var dataSource = http.RequestServices.GetRequiredService<NpgsqlDataSource>();
            var organizationId = tenant.FarmId.Value;
            var method = http.Request.Method.ToUpperInvariant();
            var path = http.Request.Path.Value ?? string.Empty;
            var cancellationToken = http.RequestAborted;

            var claim = await ClaimAsync(dataSource, organizationId, userId, key, method, path, cancellationToken).ConfigureAwait(false);
            switch (claim)
            {
                case Claim.Replay replay:
                    http.Response.Headers["Idempotent-Replayed"] = "true";
                    return replay.Response is null
                        ? Results.StatusCode(replay.StatusCode)
                        : Results.Json(replay.Response.Value, statusCode: replay.StatusCode);
                case Claim.Mismatch:
                    return Results.Problem(
                        title: "Idempotency key reused",
                        detail: "This Idempotency-Key was already used for a different request.",
                        statusCode: StatusCodes.Status422UnprocessableEntity);
                case Claim.InFlight:
                    http.Response.Headers.RetryAfter = "2";
                    return Results.Problem(
                        title: "Request in progress",
                        detail: "A request with this Idempotency-Key is still being processed. Retry shortly.",
                        statusCode: StatusCodes.Status429TooManyRequests);
            }

            object? result;
            try
            {
                result = await next(context).ConfigureAwait(false);
            }
            catch
            {
                await ReleaseAsync(dataSource, organizationId, userId, key, CancellationToken.None).ConfigureAwait(false);
                throw;
            }

            var statusCode = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
            if (statusCode is >= 200 and < 300)
            {
                var jsonOptions = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
                var value = (result as IValueHttpResult)?.Value;
                var body = value is null ? null : JsonSerializer.Serialize(value, value.GetType(), jsonOptions);
                await CompleteAsync(dataSource, organizationId, userId, key, statusCode, body, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                // Failures are not stored, so the client may fix the cause and retry with the same key.
                await ReleaseAsync(dataSource, organizationId, userId, key, CancellationToken.None).ConfigureAwait(false);
            }

            return result;
        });

    private abstract record Claim
    {
        public sealed record Acquired : Claim;

        public sealed record Replay(int StatusCode, JsonElement? Response) : Claim;

        public sealed record Mismatch : Claim;

        public sealed record InFlight : Claim;
    }

    private static async Task<Claim> ClaimAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid userId,
        Guid key,
        string method,
        string path,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (var insert = connection.CreateCommand())
        {
            insert.CommandText = """
                insert into public.api_idempotency_keys (organization_id, user_id, idempotency_key, method, path)
                values (@org_id, @user_id, @key, @method, @path)
                on conflict (organization_id, user_id, idempotency_key) do update
                    set created_at = now()
                    where api_idempotency_keys.completed_at is null
                      and api_idempotency_keys.created_at < now() - @abandoned
                      and api_idempotency_keys.method = excluded.method
                      and api_idempotency_keys.path = excluded.path
                returning 1;
                """;
            AddKey(insert, organizationId, userId, key);
            insert.Parameters.AddWithValue("method", NpgsqlDbType.Text, method);
            insert.Parameters.AddWithValue("path", NpgsqlDbType.Text, path);
            insert.Parameters.AddWithValue("abandoned", NpgsqlDbType.Interval, AbandonedAfter);
            if (await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null)
            {
                if (Random.Shared.Next(200) == 0)
                {
                    await PurgeExpiredAsync(connection, cancellationToken).ConfigureAwait(false);
                }

                return new Claim.Acquired();
            }
        }

        await using var select = connection.CreateCommand();
        select.CommandText = """
            select method, path, status_code, response::text, completed_at is not null
            from public.api_idempotency_keys
            where organization_id = @org_id and user_id = @user_id and idempotency_key = @key;
            """;
        AddKey(select, organizationId, userId, key);
        await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return new Claim.InFlight();
        }

        if (reader.GetString(0) != method || reader.GetString(1) != path)
        {
            return new Claim.Mismatch();
        }

        if (!reader.GetBoolean(4))
        {
            return new Claim.InFlight();
        }

        JsonElement? response = reader.IsDBNull(3)
            ? null
            : JsonDocument.Parse(reader.GetString(3)).RootElement.Clone();
        return new Claim.Replay(reader.GetInt32(2), response);
    }

    private static async Task CompleteAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid userId,
        Guid key,
        int statusCode,
        string? body,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            update public.api_idempotency_keys
            set status_code = @status, response = @response::jsonb, completed_at = now()
            where organization_id = @org_id and user_id = @user_id and idempotency_key = @key;
            """;
        AddKey(command, organizationId, userId, key);
        command.Parameters.AddWithValue("status", NpgsqlDbType.Integer, statusCode);
        command.Parameters.AddWithValue("response", NpgsqlDbType.Text, (object?)body ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task ReleaseAsync(
        NpgsqlDataSource dataSource,
        Guid organizationId,
        Guid userId,
        Guid key,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            delete from public.api_idempotency_keys
            where organization_id = @org_id and user_id = @user_id and idempotency_key = @key and completed_at is null;
            """;
        AddKey(command, organizationId, userId, key);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task PurgeExpiredAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "delete from public.api_idempotency_keys where created_at < now() - interval '7 days';";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddKey(NpgsqlCommand command, Guid organizationId, Guid userId, Guid key)
    {
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, organizationId);
        command.Parameters.AddWithValue("user_id", NpgsqlDbType.Uuid, userId);
        command.Parameters.AddWithValue("key", NpgsqlDbType.Uuid, key);
    }
}
