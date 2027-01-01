using MicroFarmManager.Infrastructure.Persistence;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Shared visibility rules for the delivery panel and route queries.</summary>
internal static class DeliveryStopFilters
{
    /// <summary>A delivered checkout stays visible: it can be the record of an older plan's first box.</summary>
    public static readonly string NotAwaitingPrepaid = $"""
        and not o.subscription_delivery_hidden
        and (o.status = 'delivered' or not {PlanCheckouts.Is("o")})
        """;
}
