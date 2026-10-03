using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Per-farm sequential order numbers from public.next_order_number: so-1004 for orders the farm
/// takes, ts-1005 for orders placed in Tatsoi. Both share one counter and skip numbers in use.
/// </summary>
public static class OrderNumbers
{
    public const string Farm = "so";
    public const string Tatsoi = "ts";

    public static Task<string> NextAsync(MicroFarmDbContext db, Guid organizationId, string prefix, CancellationToken cancellationToken) =>
        db.Database
            .SqlQuery<string>($"select public.next_order_number({organizationId}, {prefix}) as \"Value\"")
            .SingleAsync(cancellationToken);

    public static async Task<string> NextAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, string prefix, CancellationToken cancellationToken)
    {
        await using var cmd = EndpointHelpers.Sql(connection, transaction, "select public.next_order_number(@organization_id, @prefix)");
        cmd.Parameters.AddWithValue("organization_id", organizationId);
        cmd.Parameters.AddWithValue("prefix", prefix);
        return (string)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }
}
