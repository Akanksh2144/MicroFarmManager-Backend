using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Trays a partial harvest leaves growing. Closing a batch that still has them
/// is an explicit choice (closeBatch on the harvest log or the harvest task);
/// without it the batch stays harvesting and its harvest task stays open.
/// </summary>
internal static class RemainingTrays
{
    public const string CloseReason = "Batch closed after a partial harvest";

    /// <summary>
    /// Batches whose trays were never created count logged harvests against the tray count.
    /// </summary>
    public static async Task<int> CountAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var count = EndpointHelpers.Sql(connection, transaction, """
            select case
                when exists (select 1 from public.batch_trays where batch_id = @batch_id and organization_id = @org_id)
                    then (select count(*) from public.batch_trays
                          where batch_id = @batch_id and organization_id = @org_id and status not in ('harvested', 'culled'))::int
                else greatest(coalesce(b.tray_count_started, b.tray_count_planned)
                    - coalesce((select sum(h.trays_harvested) from public.harvest_logs h
                                where h.batch_id = b.id and h.organization_id = b.organization_id), 0), 0)::int
            end
            from public.batches b
            where b.id = @batch_id and b.organization_id = @org_id
            """);
        count.Parameters
            .AddTyped("batch_id", NpgsqlDbType.Uuid, batchId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
        return await count.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is int remaining ? remaining : 0;
    }

    public static async Task CullAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid orgId,
        Guid batchId,
        CancellationToken cancellationToken)
    {
        await using var cull = EndpointHelpers.Sql(connection, transaction, """
            update public.batch_trays
            set status = 'culled', cull_reason = @reason, culled_at = now()
            where batch_id = @batch_id and organization_id = @org_id and status not in ('harvested', 'culled')
            """);
        cull.Parameters
            .AddTyped("batch_id", NpgsqlDbType.Uuid, batchId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
            .AddTyped("reason", NpgsqlDbType.Text, CloseReason);
        await cull.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
