using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

internal static class EndpointHelpers
{
    /// <summary>Set once at startup; database failures that are not the caller's fault are logged here.</summary>
    public static ILogger? Logger { get; set; }

    /// <summary>
    /// The schema carries real constraints (unique batch numbers, production
    /// type integrity, timeline ordering). Translating them into HTTP responses
    /// makes the database the single validation authority instead of duplicating
    /// every rule in C#.
    /// </summary>
    public static async Task<IResult> SaveAsync(
        DbContext db,
        Func<IResult> onSuccess,
        CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return onSuccess();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres)
        {
            return DatabaseProblem(postgres);
        }
    }

    /// <summary>
    /// Runs a schema function (allocation, fulfilment, cancellation...) in a
    /// transaction with <c>request.jwt.claim.sub</c> set, so the function's
    /// <c>auth.uid()</c> permission checks see the caller.
    /// </summary>
    public static async Task<IResult> CallFunctionAsync(
        NpgsqlDataSource dataSource,
        Guid userId,
        string sql,
        Action<NpgsqlParameterCollection> bind,
        Func<object?, IResult> onSuccess,
        CancellationToken cancellationToken) =>
        await ExecuteAsCallerAsync(
            dataSource,
            userId,
            async (connection, transaction) =>
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                bind(command.Parameters);
                var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                return onSuccess(result is DBNull ? null : result);
            },
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Runs raw SQL writes in one transaction with <c>request.jwt.claim.sub</c>
    /// set, so audit triggers stamp the caller and schema functions see
    /// <c>auth.uid()</c>. Commits only when <paramref name="work"/> returns a
    /// 2xx result; Postgres errors (including deferred constraint failures at
    /// commit) become ProblemDetails.
    /// </summary>
    public static async Task<IResult> ExecuteAsCallerAsync(
        NpgsqlDataSource dataSource,
        Guid? userId,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using (var claim = new NpgsqlCommand("select set_config('request.jwt.claim.sub', @user_id, true)", connection, transaction))
            {
                claim.Parameters.AddWithValue("user_id", userId?.ToString() ?? string.Empty);
                await claim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            var result = await work(connection, transaction).ConfigureAwait(false);
            if (IsSuccess(result))
            {
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
        catch (PostgresException postgres)
        {
            return DatabaseProblem(postgres);
        }
    }

    public static bool IsSuccess(IResult result) =>
        result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 };

    public static NpgsqlCommand Sql(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql) =>
        new(sql, connection, transaction);

    public static NpgsqlParameterCollection AddTyped(
        this NpgsqlParameterCollection parameters,
        string name,
        NpgsqlDbType type,
        object? value)
    {
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
        return parameters;
    }

    public static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public static IResult DatabaseProblem(PostgresException postgres) =>
            postgres.SqlState switch
            {
                PostgresErrorCodes.RaiseException when postgres.MessageText.StartsWith("Unauthorized", StringComparison.Ordinal) => Results.Problem(
                    title: "Forbidden",
                    detail: "You do not have permission to perform this action.",
                    statusCode: StatusCodes.Status403Forbidden),
                PostgresErrorCodes.RaiseException => Results.Problem(
                    title: "Rejected",
                    detail: postgres.MessageText,
                    statusCode: StatusCodes.Status409Conflict),
                PostgresErrorCodes.UniqueViolation => Results.Problem(
                    title: "Duplicate value",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status409Conflict),
                PostgresErrorCodes.ForeignKeyViolation => Results.Problem(
                    title: "Related record not found",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.CheckViolation => Results.Problem(
                    title: "Constraint violated",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.NotNullViolation => Results.Problem(
                    title: "Missing required value",
                    detail: Describe(postgres),
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.StringDataRightTruncation => Results.Problem(
                    title: "Value too long",
                    detail: "One of the supplied values exceeds its maximum length.",
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.NumericValueOutOfRange => Results.Problem(
                    title: "Value out of range",
                    detail: "One of the supplied numbers is outside the allowed range.",
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.InvalidTextRepresentation
                    or PostgresErrorCodes.InvalidDatetimeFormat
                    or PostgresErrorCodes.DatetimeFieldOverflow => Results.Problem(
                    title: "Invalid value",
                    detail: "One of the supplied values has an invalid format.",
                    statusCode: StatusCodes.Status400BadRequest),
                PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected => Results.Problem(
                    title: "Concurrent update",
                    detail: "The record was changed by another request. Retry the operation.",
                    statusCode: StatusCodes.Status409Conflict),
                PostgresErrorCodes.InsufficientPrivilege => ServerFault(postgres, "The server is not permitted to perform this operation. The problem has been logged."),
                _ => ServerFault(postgres, $"The database rejected the request (SQLSTATE {postgres.SqlState})."),
            };

    private static IResult ServerFault(PostgresException postgres, string detail)
    {
        Logger?.LogError(postgres, "Database error {SqlState}: {Message}", postgres.SqlState, postgres.MessageText);
        return Results.Problem(
            title: "Database error",
            detail: detail,
            statusCode: StatusCodes.Status500InternalServerError);
    }

    /// <summary>
    /// Shapes a value to the schema's code format (<c>^[a-z0-9_-]{2,50}$</c>,
    /// lowercase) used by SKUs, order, task and account numbers and location
    /// codes: lowercase, runs of other characters become a single hyphen.
    /// </summary>
    public static string ToCode(string value)
    {
        var code = Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9_-]+", "-").Trim('-');
        return code.Length > 50 ? code[..50].TrimEnd('-') : code;
    }

    public static bool IsValidCode(string code) => Regex.IsMatch(code, "^[a-z0-9_-]{2,50}$");

    /// <summary>The last <paramref name="length"/> characters, or all of them if shorter.</summary>
    public static string Tail(string value, int length) =>
        value.Length <= length ? value : value[^length..];

    public static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]>
        {
            [field] = [message],
        });

    public static IResult NotFound(string detail) => Results.Problem(
        title: "Not found",
        detail: detail,
        statusCode: StatusCodes.Status404NotFound);

    public static IResult FacilityForbidden() => Results.Problem(
        title: "Forbidden",
        detail: "You do not have access to this facility.",
        statusCode: StatusCodes.Status403Forbidden);

    private static string Describe(PostgresException postgres) =>
        string.IsNullOrWhiteSpace(postgres.ConstraintName)
            ? postgres.MessageText
            : $"{postgres.MessageText} (constraint: {postgres.ConstraintName})";
}
