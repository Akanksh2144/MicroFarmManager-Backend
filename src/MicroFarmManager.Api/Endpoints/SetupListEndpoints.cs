using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// The "Get ready to sell" list on Home. Each tick is worked out from what the brand has really
/// done, and only whether the list is hidden is stored. It's for people who can manage the brand,
/// because every step on it is theirs to take.
/// </summary>
public static class SetupListEndpoints
{
    /// <param name="Hidden">The brand hid the list. Settings can bring it back.</param>
    /// <param name="Product">It has a product.</param>
    /// <param name="Logo">It has a logo.</param>
    /// <param name="Delivery">It has a delivery area that covers somewhere, the same check checkout makes.</param>
    /// <param name="Payments">A payment provider is connected.</param>
    /// <param name="Team">Someone else has joined or been invited.</param>
    public sealed record SetupListResponse(bool Hidden, bool Product, bool Logo, bool Delivery, bool Payments, bool Team);

    /// <param name="Hidden">Required, so an empty body can't hide the list by accident.</param>
    public sealed record UpdateSetupListRequest(bool? Hidden);

    public static IEndpointRouteBuilder MapSetupListEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/organization/setup-list").RequireAuthorization();

        group.MapGet("/", GetAsync)
            .WithName("GetSetupList")
            .RequirePermission("organization:manage")
            .Produces<SetupListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        group.MapPut("/", UpdateAsync)
            .WithName("UpdateSetupList")
            .RequirePermission("organization:manage")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        return app;
    }

    /// <summary>
    /// A select expression: the payment gateways a brand can charge through, as a sorted text[].
    /// Connected Razorpay or Stripe keys are enough; webhook delivery is confirmed separately in Settings.
    /// </summary>
    private static string PaymentProvidersSql(string organizationIdColumn) => $"""
        array(select ic.provider::text from public.integration_connections ic
              where ic.organization_id = {organizationIdColumn}
                and ((ic.provider = 'razorpay' and ic.credential_type = 'razorpay_keys')
                     or (ic.provider = 'stripe' and ic.credential_type = 'stripe_keys'))
              order by ic.provider)
        """;

    private static async Task<IResult> GetAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand($"""
            select o.setup_list_hidden_at is not null,
                   exists (select 1 from public.products p where p.organization_id = o.id),
                   coalesce(btrim(o.logo_url), '') <> '',
                   {AppDeliveryCoverage.HasAreaSql},
                   cardinality({PaymentProvidersSql("o.id")}) > 0,
                   (select count(*) from public.organization_memberships m
                    where m.organization_id = o.id and m.status in ('active', 'pending_invite')) > 1
            from public.organizations o
            where o.id = @org_id
            """);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? Results.Ok(new SetupListResponse(
                reader.GetBoolean(0),
                reader.GetBoolean(1),
                reader.GetBoolean(2),
                reader.GetBoolean(3),
                reader.GetBoolean(4),
                reader.GetBoolean(5)))
            : EndpointHelpers.NotFound("The brand was not found.");
    }

    private static async Task<IResult> UpdateAsync(
        [FromBody] UpdateSetupListRequest request,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        if (request.Hidden is not { } hidden)
        {
            return EndpointHelpers.Invalid("hidden", "Say whether the list is hidden.");
        }

        await using var command = dataSource.CreateCommand("""
            update public.organizations
            set setup_list_hidden_at = case when @hidden then coalesce(setup_list_hidden_at, now()) end
            where id = @org_id
            """);
        command.Parameters.AddWithValue("hidden", NpgsqlDbType.Boolean, hidden);
        command.Parameters.AddWithValue("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return Results.NoContent();
    }
}
