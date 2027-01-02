using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <param name="By">Who on our team paused it. Null when their login is gone.</param>
internal sealed record BrandPause(DateTimeOffset At, string? By);

internal static class PauseEnds
{
    public const string Paid = "paid";

    /// <summary>Our team started the orders again without a payment.</summary>
    public const string Team = "team";
}

/// <summary>
/// A brand whose online orders our team paused because of a bill. Customers can't place new ones in its app, its web store
/// or Shiso. Everything else keeps working: its panel, its shop counter, and the orders it already has.
/// </summary>
internal static class BrandPauses
{
    /// <summary>Whether a brand is paused, for a query that already has its id.</summary>
    public static string IsPausedSql(string organization) =>
        $"exists (select 1 from public.platform_pauses pause where pause.organization_id = {organization} and pause.ended_at is null)";

    /// <summary>Null while the brand takes online orders.</summary>
    public static async Task<BrandPause?> OpenAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(connection, transaction, """
            select p.paused_at, coalesce(nullif(btrim(u.email), ''), nullif(btrim(u.phone), ''))
            from public.platform_pauses p left join auth.users u on u.id = p.paused_by
            where p.organization_id = @org_id and p.ended_at is null
            """);
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new(reader.GetFieldValue<DateTimeOffset>(0), reader.IsDBNull(1) ? null : reader.GetString(1))
            : null;
    }

    /// <summary>Every brand that's paused now.</summary>
    public static async Task<HashSet<Guid>> AllAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var load = new NpgsqlCommand("select organization_id from public.platform_pauses where ended_at is null", connection);
        var paused = new HashSet<Guid>();
        await using var reader = await load.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            paused.Add(reader.GetGuid(0));
        }

        return paused;
    }

    /// <summary>What a customer is told when the brand is paused, or null. Asked again as an order is saved, so none slips through.</summary>
    public static async Task<IResult?> RefuseAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, CancellationToken cancellationToken)
    {
        await using var load = EndpointHelpers.Sql(
            connection, transaction, $"select o.name from public.organizations o where o.id = @org_id and {IsPausedSql("o.id")}");
        load.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, organizationId);
        return await load.ExecuteScalarAsync(cancellationToken) is string name ? NotTakingOrders(name) : null;
    }

    /// <summary>Says nothing about why. That's between the brand and us.</summary>
    public static IResult NotTakingOrders(string brand) => Results.Problem(
        title: "Not taking orders", detail: $"{brand} isn't taking orders right now.", statusCode: StatusCodes.Status409Conflict,
        extensions: new Dictionary<string, object?> { ["code"] = "orders_paused" });

    /// <summary>Pauses a brand for its oldest bill, and has its owner told. The brand is locked and <paramref name="bill"/> may be paused for.</summary>
    public static async Task StartAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, PlatformBill bill, Guid? userId, CancellationToken cancellationToken)
    {
        await using var start = EndpointHelpers.Sql(connection, transaction, $"""
            insert into public.platform_pauses (organization_id, bill_id, paused_by) values (@org_id, @bill_id, @user_id);
            insert into public.platform_bill_notices (organization_id, bill_id, kind) values (@org_id, @bill_id, '{BillNoticeKinds.Paused}')
            """);
        start.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, bill.OrganizationId)
            .AddTyped("bill_id", NpgsqlDbType.Uuid, bill.Id)
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        await start.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// Ends a pause and has the owner told. With <see cref="PauseEnds.Paid"/> it only ends once no bill is left that a brand
    /// can be paused for.
    /// </summary>
    /// <returns>Whether it ended now.</returns>
    public static async Task<bool> EndAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid organizationId, string why, Guid? userId, CancellationToken cancellationToken)
    {
        await using var end = EndpointHelpers.Sql(connection, transaction, $"""
            with ended as (
                update public.platform_pauses p set ended_at = clock_timestamp(), ended_by = @user_id, ended_why = @why
                where p.organization_id = @org_id and p.ended_at is null
                  and (@why <> '{PauseEnds.Paid}' or not exists (
                      select 1 from public.platform_bill_notices n
                      join public.platform_bills b on b.id = n.bill_id
                      {PlatformBills.PaidSql}
                      where n.organization_id = p.organization_id and n.kind = '{BillNoticeKinds.MayPause}'
                        and n.pause_from <= private.brand_today(p.organization_id) and b.total > coalesce(paid.covered, 0)))
                returning p.organization_id, p.bill_id)
            insert into public.platform_bill_notices (organization_id, bill_id, kind)
            select e.organization_id, e.bill_id, '{BillNoticeKinds.Started}' from ended e
            """);
        end.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("why", NpgsqlDbType.Text, why)
            .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
        return await end.ExecuteNonQueryAsync(cancellationToken) > 0;
    }
}
