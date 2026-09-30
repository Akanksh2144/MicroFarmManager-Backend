using System.Data.Common;
using MicroFarmManager.Application.Abstractions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace MicroFarmManager.Infrastructure.Persistence;

/// <summary>
/// Sets <c>request.jwt.claim.sub</c> on every EF connection so schema
/// triggers that stamp <c>auth.uid()</c> (updated_by_user_id audit columns)
/// record the caller instead of NULL. Runs on every open, so a pooled
/// connection never carries a previous request's user.
/// </summary>
public sealed class CallerClaimInterceptor(ICallerContext caller) : DbConnectionInterceptor
{
    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = CreateCommand(connection);
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = CreateCommand(connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
