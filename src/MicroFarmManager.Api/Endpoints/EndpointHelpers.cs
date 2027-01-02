using System.Globalization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Errors;
using MicroFarmManager.Infrastructure.Persistence;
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
    /// every rule in C#. A concurrent write to a row-versioned record becomes a
    /// 409; server faults become a generic 500 problem.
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
        catch (DbUpdateConcurrencyException)
        {
            return PostgresProblems.Concurrency();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres)
        {
            return DatabaseProblem(postgres);
        }
    }

    /// <summary>
    /// Saves pending deletes. Returns false when the rows are still referenced
    /// (a restricting foreign key, or a trigger such as the blend-total check),
    /// leaving the context empty so the caller can archive instead.
    /// </summary>
    public static async Task<bool> TryDeleteAsync(DbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.RaiseException,
        })
        {
            db.ChangeTracker.Clear();
            return false;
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

    /// <summary>An amount the way people write it: ₹1,250.00.</summary>
    public static string MoneyText(decimal amount, string currency) =>
        $"{(amount < 0m ? "-" : string.Empty)}{Symbol(currency)}{Math.Abs(amount).ToString("#,##0.00", CultureInfo.InvariantCulture)}";

    /// <summary>A price inside a sentence, as the panel writes it: ₹500, ₹1,00,000 or ₹499.50.</summary>
    public static string PriceText(decimal amount, string currency) =>
        $"{Symbol(currency)}{amount.ToString(amount == decimal.Truncate(amount) ? "#,##0" : "#,##0.00", currency == "INR" ? Indian : NumberFormatInfo.InvariantInfo)}";

    private static readonly NumberFormatInfo Indian = new() { NumberGroupSizes = [3, 2] };

    private static string Symbol(string currency) => currency switch
    {
        "INR" => "₹",
        "USD" => "$",
        "EUR" => "€",
        "GBP" => "£",
        _ => $"{currency} ",
    };

    public static string? NullIfBlank(string? value) => TrimOrNull(value);

    /// <summary>
    /// A <c>%term%</c> pattern for ILIKE with <c>\</c>, <c>%</c> and <c>_</c> escaped
    /// (PostgreSQL's default LIKE escape is backslash); null for a blank term.
    /// </summary>
    public static string? ContainsPattern(string? term) =>
        TrimOrNull(term) is { } t
            ? $"%{t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%"
            : null;

    /// <summary>Request-caused errors become 4xx problems; anything else is logged and answered with a generic 500 problem.</summary>
    public static IResult DatabaseProblem(PostgresException postgres)
    {
        if (PostgresProblems.TryMap(postgres, out var mapped, Logger))
        {
            return mapped;
        }

        Logger?.LogError(postgres, "Database error {SqlState}: {Message}", postgres.SqlState, postgres.MessageText);
        return Results.Problem(
            title: "Database error",
            detail: postgres.SqlState == PostgresErrorCodes.InsufficientPrivilege
                ? "The server is not permitted to perform this operation. The problem has been logged."
                : $"The database rejected the request (SQLSTATE {postgres.SqlState}).",
            statusCode: StatusCodes.Status500InternalServerError);
    }

    /// <summary>The organization's IANA time zone; null or unknown zones read as UTC in FarmClock.</summary>
    public static async Task<string?> FarmTimeZoneAsync(MicroFarmDbContext db, CancellationToken cancellationToken) =>
        (await FarmTimeZones.LoadAsync(db, cancellationToken).ConfigureAwait(false)).Organization;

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

    public static IResult InUse(string detail) => Results.Problem(
        title: "Record in use",
        detail: detail,
        statusCode: StatusCodes.Status409Conflict);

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
}
