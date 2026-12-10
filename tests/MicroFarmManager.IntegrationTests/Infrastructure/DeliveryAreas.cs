using System.Net;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

public static class DeliveryAreas
{
    /// <summary>
    /// A delivery area that delivers any day and takes orders for tomorrow until 23:59 tomorrow, so a test
    /// can order for "tomorrow" at any time of day. Pass days or a cutoff to test the day and cutoff rules.
    /// </summary>
    public static async Task<Guid> AddDeliveryAreaAsync(
        this TestFarm farm,
        string pincode,
        string? name = null,
        short[]? deliveryDays = null,
        short cutoffDaysBefore = 0,
        string cutoffTime = "23:59")
    {
        var area = await farm.Client.PostExpectingAsync("/api/v1/delivery-zones", new
        {
            name = name ?? $"Area {Guid.NewGuid():N}"[..14],
            deliveryDays = deliveryDays ?? [],
            cutoffDaysBefore,
            cutoffTime,
            postalCodes = new[] { pincode },
        }, HttpStatusCode.Created);
        return area.Id();
    }
}
