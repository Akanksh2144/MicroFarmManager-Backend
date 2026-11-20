using System.Security.Claims;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Flat household delivery rate, free-over threshold, and minimum order for
/// Shiso and branded one-time baskets. Saved without needing a branded app.
/// </summary>
public static class HouseholdDeliveryEndpoints
{
    public sealed record HouseholdDeliveryRequest(
        decimal? DeliveryCharge,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount);

    public sealed record HouseholdDeliveryResponse(
        decimal? DeliveryCharge,
        decimal? FreeDeliveryLimit,
        decimal? MinimumOrderAmount);

    public static IEndpointRouteBuilder MapHouseholdDeliveryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/storefront/household-delivery").RequireAuthorization().RequireActiveMember();
        group.MapGet("/", GetAsync).WithName("GetHouseholdDelivery").RequirePermission("crops:view", "crops:manage");
        group.MapPut("/", PutAsync).WithName("PutHouseholdDelivery").RequirePermission("crops:manage");
        return app;
    }

    public static Dictionary<string, string[]> Validate(HouseholdDeliveryRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        Money(errors, "deliveryCharge", request.DeliveryCharge,
            "Enter a delivery charge of zero or more, with at most two decimal places.");
        Money(errors, "freeDeliveryLimit", request.FreeDeliveryLimit,
            "Enter a free delivery limit of zero or more, with at most two decimal places.");
        Money(errors, "minimumOrderAmount", request.MinimumOrderAmount,
            "Enter a minimum order of zero or more, with at most two decimal places.");
        return errors;
    }

    private static async Task<IResult> GetAsync(
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand("""
            select delivery_charge, free_delivery_limit, minimum_order_amount
            from public.branded_app_settings
            where organization_id = @org_id
            """, connection);
        command.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, tenant.FarmId.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return Results.Ok(new HouseholdDeliveryResponse(null, null, null));
        }

        return Results.Ok(Read(reader));
    }

    private static async Task<IResult> PutAsync(
        HouseholdDeliveryRequest request,
        ClaimsPrincipal user,
        [FromServices] ITenantContext tenant,
        [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var errors = Validate(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        var orgId = tenant.FarmId.Value;
        return await EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), async (connection, transaction) =>
        {
            await using var command = EndpointHelpers.Sql(connection, transaction, """
                insert into public.branded_app_settings (
                    organization_id, delivery_charge, free_delivery_limit, minimum_order_amount)
                values (
                    @org_id, @delivery_charge, @free_delivery_limit, @minimum_order_amount)
                on conflict (organization_id) do update set
                    delivery_charge = excluded.delivery_charge,
                    free_delivery_limit = excluded.free_delivery_limit,
                    minimum_order_amount = excluded.minimum_order_amount,
                    updated_at = now()
                returning delivery_charge, free_delivery_limit, minimum_order_amount
                """);
            command.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, orgId)
                .AddTyped("delivery_charge", NpgsqlDbType.Numeric, request.DeliveryCharge)
                .AddTyped("free_delivery_limit", NpgsqlDbType.Numeric, request.FreeDeliveryLimit)
                .AddTyped("minimum_order_amount", NpgsqlDbType.Numeric, request.MinimumOrderAmount);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            return Results.Ok(Read(reader));
        }, cancellationToken).ConfigureAwait(false);
    }

    private static HouseholdDeliveryResponse Read(NpgsqlDataReader reader) => new(
        Money(reader, 0),
        Money(reader, 1),
        Money(reader, 2));

    private static decimal? Money(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDecimal(ordinal);

    private static void Money(Dictionary<string, string[]> errors, string field, decimal? value, string message)
    {
        if (value is null)
        {
            return;
        }

        if (value < 0 || value >= 10_000_000_000m || decimal.Round(value.Value, 2) != value)
        {
            errors[field] = [message];
        }
    }
}
