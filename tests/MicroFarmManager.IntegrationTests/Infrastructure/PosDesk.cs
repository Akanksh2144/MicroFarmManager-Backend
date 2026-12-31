using System.Net;
using System.Text.Json;

namespace MicroFarmManager.IntegrationTests.Infrastructure;

/// <summary>A counter that can sell: its device, and who is at it.</summary>
/// <param name="Device">Signed in as the device, not as a person.</param>
public sealed record PosDesk(TestFarm Brand, Guid CounterId, HttpClient Device, string Token, Guid SellerId, Guid ManagerId, Guid UnlockId, string NextBill)
{
    public const string SellerPin = "4826";
    public const string ManagerPin = "7093";
}

/// <summary>Brands with a shop people walk into, and what is sold there.</summary>
public static class PosDesks
{
    public const string Settings = "/api/v1/pos-settings";
    public const string Pos = "/api/v1/pos";
    public const string Gstin = "36ABCDE1234F1Z5";

    /// <summary>POS switched on, an address, what it is for GST, a seller called Asha and a manager called Ravi.</summary>
    public static async Task<TestFarm> PosBrandAsync(this ApiFactory factory, string label, string gstType = "registered")
    {
        var brand = await factory.CreateBrandAsync(label);
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/organization/modules/pos", new { enabled = true }, HttpStatusCode.OK);
        await IntegrationDatabase.ExecuteAsync("""
            update public.organizations set tax_id = @gstin, fssai = '10012022000123', upi_id = 'shop@okaxis', contact_phone = '+914012345678' where id = @id;
            update public.facilities set address_line1 = '4 Market Road', city = 'Hyderabad', state_province = 'Telangana', postal_code = '500089', country = 'IN'
            where organization_id = @id;
            """, ("id", brand.OrganizationId), ("gstin", Gstin));
        await brand.Client.SendExpectingAsync(
            HttpMethod.Put, Settings, new { sellerDiscountPercent = 10, lockAfterMinutes = 5, gstType }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Settings}/staff", new { name = "Asha", kind = "seller", pin = PosDesk.SellerPin }, HttpStatusCode.OK);
        await brand.Client.PostExpectingAsync($"{Settings}/staff", new { name = "Ravi", kind = "manager", pin = PosDesk.ManagerPin }, HttpStatusCode.OK);
        return brand;
    }

    public static async Task<PosDesk> DeskAsync(this ApiFactory factory, string label, string gstType = "registered") =>
        await factory.CounterAsync(await factory.PosBrandAsync(label, gstType), "Counter 1");

    /// <summary>A new counter with its device set up and Asha's PIN entered.</summary>
    public static async Task<PosDesk> CounterAsync(this ApiFactory factory, TestFarm brand, string name)
    {
        var page = await brand.Client.PostExpectingAsync($"{Settings}/counters", new { name }, HttpStatusCode.OK);
        var counter = page.GetProperty("counters").EnumerateArray().Single(c => c.Text("name") == name).Id();
        var (code, token) = await factory.PairAsync();
        await brand.Client.PostExpectingAsync($"{Settings}/counters/{counter}/device", new { code }, HttpStatusCode.OK);

        Guid Person(string who) => page.GetProperty("staff").EnumerateArray().Single(s => s.Text("name") == who).Id();
        var device = factory.CreateClient(token);
        var unlocked = await device.PostExpectingAsync($"{Pos}/unlock", new { staffId = Person("Asha"), pin = PosDesk.SellerPin }, HttpStatusCode.OK);
        var start = await device.GetExpectingOkAsync($"{Pos}/start");
        return new PosDesk(
            brand, counter, device, token, Person("Asha"), Person("Ravi"), unlocked.GetProperty("unlockId").GetGuid(), start.Text("nextBillNumber"));
    }

    /// <summary>What a new device shows on its screen, and the secret it keeps.</summary>
    public static async Task<(string Code, string Token)> PairAsync(this ApiFactory factory)
    {
        using var nobody = factory.CreateClient();
        var made = await nobody.PostExpectingAsync($"{Pos}/pairings", new { deviceName = "Android tablet" }, HttpStatusCode.OK);
        return (made.Text("code"), made.Text("token"));
    }

    /// <summary>Something for sale, with its price and its GST.</summary>
    public static async Task<Guid> ItemAsync(
        this TestFarm brand, string name, decimal price, decimal taxRate = 0m, bool priceIncludesTax = true, string? size = null, string? hsn = null)
    {
        var id = await BrandShop.SizeAsync(brand, name, size);
        await IntegrationDatabase.ExecuteAsync("""
            update public.products set unit_price = @price, tax_rate_percent = @rate, price_includes_tax = @inside, hsn_sac_code = @hsn where id = @id
            """, ("id", id), ("price", price), ("rate", taxRate), ("inside", priceIncludesTax), ("hsn", hsn));
        return id;
    }

    /// <summary>A sale the POS would send, paid in cash to the rupee unless <paramref name="more"/> says otherwise.</summary>
    public static Dictionary<string, object?> Sale(
        this PosDesk desk, string billNumber, decimal total, object[] lines, params (string Key, object? Value)[] more)
    {
        var sale = new Dictionary<string, object?>
        {
            ["id"] = Guid.NewGuid(),
            ["billNumber"] = billNumber,
            ["unlockId"] = desk.UnlockId,
            ["lines"] = lines,
            ["expectedTotal"] = total,
            ["payments"] = total > 0m ? new object[] { new { method = "cash", amount = total } } : [],
        };
        foreach (var (key, value) in more)
        {
            sale[key] = value;
        }

        return sale;
    }

    public static Task<JsonElement> SellAsync(this PosDesk desk, object sale, HttpStatusCode expected = HttpStatusCode.OK) =>
        desk.Device.PostExpectingAsync($"{Pos}/sales", sale, expected);

    /// <summary>Refused, with the word the POS acts on.</summary>
    public static async Task<JsonElement> RefusedAsync(this PosDesk desk, object sale, HttpStatusCode status, string code)
    {
        var problem = await desk.SellAsync(sale, status);
        Xunit.Assert.Equal(code, problem.Text("code"));
        return problem;
    }

    public static object Line(Guid productId, int quantity = 1) => new { productId, quantity };
}
