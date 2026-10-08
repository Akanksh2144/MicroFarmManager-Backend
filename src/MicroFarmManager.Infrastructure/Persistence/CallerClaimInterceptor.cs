using System.Data.Common;
using MicroFarmManager.Application.Abstractions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MicroFarmManager.Infrastructure.Persistence;

/// <summary>
/// Sets <c>request.jwt.claim.sub</c> on EF connections so schema triggers that
/// stamp <c>auth.uid()</c> (updated_by_user_id audit columns) record the caller
/// instead of NULL.
/// <para>
/// Only writes read the claim: mfm_api bypasses RLS, and no view or LINQ query
/// calls auth.uid(). So the claim is set once per connection open, right before
/// the first command that may write: anything EF did not generate from a LINQ
/// query (SaveChanges, ExecuteUpdate/ExecuteDelete, raw SQL not starting with
/// <see cref="ReadOnlyTag"/>), or the start of a transaction, since raw Npgsql
/// writes on the EF connection run inside one.
/// Plain LINQ reads skip that extra database round trip, which was about 30% of
/// the API's round trips and costs a full Singapore-to-Mumbai trip each.
/// </para>
/// <para>
/// The claim is set again after every open, so a pooled connection never carries
/// a previous request's user into a write.
/// </para>
/// </summary>
public sealed class CallerClaimInterceptor(ICallerContext caller)
    : DbConnectionInterceptor, IDbCommandInterceptor, IDbTransactionInterceptor
{
    /// <summary>First line of raw SQL that only reads, so it skips the claim like a LINQ read.</summary>
    public const string ReadOnlyTag = "-- read-only";

    private DbConnection? _claimedConnection;

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
        ForgetClaim(connection);

    public override Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ForgetClaim(connection);
        return Task.CompletedTask;
    }

    // EF calls TransactionStarting after opening the connection and before BEGIN,
    // so the claim is set outside the transaction and survives a rollback.
    public InterceptionResult<DbTransaction> TransactionStarting(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result)
    {
        EnsureClaim(connection);
        return result;
    }

    public async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
        DbConnection connection,
        TransactionStartingEventData eventData,
        InterceptionResult<DbTransaction> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureClaimAsync(connection, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        EnsureClaimBeforeWrite(command, eventData);
        return result;
    }

    public async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureClaimBeforeWriteAsync(command, eventData, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        EnsureClaimBeforeWrite(command, eventData);
        return result;
    }

    public async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureClaimBeforeWriteAsync(command, eventData, cancellationToken).ConfigureAwait(false);
        return result;
    }

    public InterceptionResult<object> ScalarExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result)
    {
        EnsureClaimBeforeWrite(command, eventData);
        return result;
    }

    public async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        await EnsureClaimBeforeWriteAsync(command, eventData, cancellationToken).ConfigureAwait(false);
        return result;
    }

    private void ForgetClaim(DbConnection connection)
    {
        if (ReferenceEquals(connection, _claimedConnection))
        {
            _claimedConnection = null;
        }
    }

    private void EnsureClaimBeforeWrite(DbCommand command, CommandEventData eventData)
    {
        if (MayWrite(command, eventData) && command.Connection is { } connection)
        {
            EnsureClaim(connection);
        }
    }

    private Task EnsureClaimBeforeWriteAsync(DbCommand command, CommandEventData eventData, CancellationToken cancellationToken) =>
        MayWrite(command, eventData) && command.Connection is { } connection
            ? EnsureClaimAsync(connection, cancellationToken)
            : Task.CompletedTask;

    private static bool MayWrite(DbCommand command, CommandEventData eventData) =>
        eventData.CommandSource != CommandSource.LinqQuery
        && !command.CommandText.StartsWith(ReadOnlyTag, StringComparison.Ordinal);

    private void EnsureClaim(DbConnection connection)
    {
        if (ReferenceEquals(connection, _claimedConnection))
        {
            return;
        }

        using var command = CreateCommand(connection);
        command.ExecuteNonQuery();
        _claimedConnection = connection;
    }

    private async Task EnsureClaimAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (ReferenceEquals(connection, _claimedConnection))
        {
            return;
        }

        await using var command = CreateCommand(connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _claimedConnection = connection;
    }

    private DbCommand CreateCommand(DbConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = "select set_config('request.jwt.claim.sub', @sub, false)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "sub";
        parameter.Value = caller.UserId?.ToString() ?? string.Empty;
        command.Parameters.Add(parameter);
        return command;
    }
}
