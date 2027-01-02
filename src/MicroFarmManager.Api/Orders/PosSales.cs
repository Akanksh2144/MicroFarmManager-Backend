using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Infrastructure.Persistence;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Orders;

/// <summary>Who a counter sale is for: the hidden walk-in customer, or someone who gave their phone number.</summary>
internal static class PosCustomers
{
    /// <summary>Every order needs a customer. This one is hidden and never active, so it isn't on any list.</summary>
    public const string WalkInAccount = "pos-walk-in";

    public const string WalkInName = "Walk-in customer";

    private const int MaxFound = 5;

    /// <summary>Customers whose number ends in the same ten digits, however it was typed, the one who bought last first.</summary>
    public static async Task<List<PosCustomerResponse>> FindAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid organizationId, string phone, CancellationToken cancellationToken)
    {
        await using var find = new NpgsqlCommand("""
            select c.id, c.name
            from public.customers c
            where c.organization_id = @org_id and c.is_active and c.phone is not null
              and right(regexp_replace(c.phone, '[^0-9]', '', 'g'), 10) = right(regexp_replace(@phone, '[^0-9]', '', 'g'), 10)
            order by (select max(o.created_at) from public.sales_orders o where o.customer_id = c.id and o.organization_id = c.organization_id)
                         desc nulls last, c.created_at, c.id
            limit @most
            """, conn, tx);
        find.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("phone", NpgsqlDbType.Text, phone)
            .AddTyped("most", NpgsqlDbType.Integer, MaxFound);
        var found = new List<PosCustomerResponse>();
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            found.Add(new PosCustomerResponse(reader.GetGuid(0), reader.GetString(1).Trim()));
        }

        return found;
    }

    /// <summary>The customer for a sale, added when nobody has that number yet. Null when the one they picked is gone.</summary>
    public static async Task<(Guid Id, string Name, string? Phone)?> ForSaleAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PosShop shop, PosSaleCustomer? wanted, CancellationToken cancellationToken)
    {
        if (wanted is null)
        {
            return (await AddAsync(conn, tx, shop, WalkInName, null, WalkInAccount, cancellationToken), WalkInName, null);
        }

        if (wanted.Id is { } id)
        {
            await using var find = new NpgsqlCommand(
                "select id, name, phone from public.customers where id = @id and organization_id = @org_id and is_active", conn, tx);
            find.Parameters.AddTyped("id", NpgsqlDbType.Uuid, id).AddTyped("org_id", NpgsqlDbType.Uuid, shop.OrganizationId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? (reader.GetGuid(0), reader.GetString(1).Trim(), reader.IsDBNull(2) ? null : reader.GetString(2))
                : null;
        }

        var phone = WhatsAppNumbers.Normalize(wanted.Phone)!;

        // Two counters can be given the same new number at the same moment.
        await using (var wait = new NpgsqlCommand("select pg_advisory_xact_lock(hashtextextended(@key, 0))", conn, tx))
        {
            wait.Parameters.AddTyped("key", NpgsqlDbType.Text, $"{shop.OrganizationId}:pos-customer:{EndpointHelpers.Tail(phone, 10)}");
            await wait.ExecuteNonQueryAsync(cancellationToken);
        }

        if ((await FindAsync(conn, tx, shop.OrganizationId, phone, cancellationToken)).FirstOrDefault() is { } known)
        {
            return (known.Id, known.Name, phone);
        }

        var name = EndpointHelpers.TrimOrNull(wanted.Name) ?? phone;
        return (await AddAsync(conn, tx, shop, name, phone, null, cancellationToken), name, phone);
    }

    /// <summary>
    /// They said yes to offers at the counter. Someone who sent STOP stays off the list, because only they can turn
    /// offers on again, and that's no reason to refuse the sale.
    /// </summary>
    /// <param name="saidAt">When, if it was without internet. What they've said since then counts more. Null for now.</param>
    public static async Task SaveYesToOffersAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid customerId, DateTimeOffset? saidAt, CancellationToken cancellationToken)
    {
        await using var save = EndpointHelpers.Sql(conn, tx, "select private.save_counter_offers_yes(@org_id, @customer_id, @said_at)");
        save.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, customerId)
            .AddTyped("said_at", NpgsqlDbType.TimestampTz, saidAt);
        await save.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>
    /// They stood in the shop, so there's no address to keep. A brand's plan can limit how many customers it has, and
    /// that must not stop someone at the counter from paying.
    /// </summary>
    private static async Task<Guid> AddAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PosShop shop, string name, string? phone, string? account, CancellationToken cancellationToken)
    {
        await using var add = new NpgsqlCommand("""
            select set_config('app.bypass_plan_limits', 'on', true);
            insert into public.customers (
                organization_id, name, contact_name, phone, account_number, customer_type, currency,
                delivery_address_line1, delivery_city, delivery_postal_code, delivery_country, is_active)
            values (
                @org_id, @name, left(@name, 100), @phone, @account, 'direct_consumer'::public.customer_type, @currency,
                '', '', '', @country, @account::text is null)
            on conflict (organization_id, account_number) do nothing;
            select set_config('app.bypass_plan_limits', '', true);
            select id from public.customers
            where organization_id = @org_id and case when @account::text is null then phone = @phone else account_number = @account end
            order by created_at desc
            limit 1;
            """, conn, tx);
        add.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, shop.OrganizationId)
            .AddTyped("name", NpgsqlDbType.Text, name)
            .AddTyped("phone", NpgsqlDbType.Text, phone)
            .AddTyped("account", NpgsqlDbType.Text, account)
            .AddTyped("currency", NpgsqlDbType.Text, shop.Currency)
            .AddTyped("country", NpgsqlDbType.Text, shop.CountryCode);
        await using var reader = await add.ExecuteReaderAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.NextResultAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return reader.GetGuid(0);
    }
}

/// <summary>
/// A sale at a counter. The order, its payments, its stock and its bill are saved in one step: all of it or none.
/// The device names the sale and its bill number, so a sale it sends again because the internet dropped is the same sale.
/// One it made without internet comes later. Its customer has paid and left, so it's saved as it was sold and never
/// refused for something that changed since; the owner gets a note instead.
/// </summary>
internal static partial class PosSales
{
    public const decimal MostMoney = 10_000_000m;

    /// <summary>The most one weighing can be: 999.999 kg, which is what its screen has room for.</summary>
    public const int MaxWeighed = 999_999;

    private const int MaxLines = 200;
    private const int MaxQuantity = 10_000;
    private const int MaxPayments = 10;
    private const int MaxName = 100;

    /// <summary>A product's name with its size, as the device has it.</summary>
    private const int MaxKeptName = 400;

    /// <summary>What an order and a bill have room for.</summary>
    private const int MaxLineName = 150;

    private const string CodeAlphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
    private const int CodeLength = 22;

    /// <summary>How a counter takes money. Card is on the shop's own machine, and UPI is to the brand's own QR.</summary>
    private static readonly string[] Methods = ["cash", "upi", "card"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>What's wrong with the request itself, before anything is looked up.</summary>
    public static IResult? Check(PosSaleRequest request)
    {
        if (request.Id == Guid.Empty)
        {
            return EndpointHelpers.Invalid(nameof(request.Id), "The sale needs an id.");
        }

        if (request.Lines is not { Count: > 0 and <= MaxLines })
        {
            return EndpointHelpers.Invalid(nameof(request.Lines), $"Add from 1 to {MaxLines} items.");
        }

        foreach (var line in request.Lines)
        {
            if (line.Unit is not (null or "g" or "ml") || (line.Unit is not null && line.ProductId is null))
            {
                return EndpointHelpers.Invalid(nameof(line.Unit), "Only an item in the list is weighed, in g or ml.");
            }

            var most = line.Unit is null ? MaxQuantity : MaxWeighed;
            if (line.Quantity < 1 || line.Quantity > most)
            {
                return EndpointHelpers.Invalid(nameof(line.Quantity), $"Enter a quantity from 1 to {most}.");
            }

            if (line.ProductId is null
                && (EndpointHelpers.TrimOrNull(line.Name) is not { Length: <= MaxName } || !IsMoney(line.UnitPrice) || line.UnitPrice <= 0))
            {
                return EndpointHelpers.Invalid(nameof(line.Name), "An item that isn't in the list needs a name and a price.");
            }

            if (line.ProductId is not null && request.Offline is null && line.UnitPrice is not null)
            {
                return EndpointHelpers.Invalid(nameof(line.UnitPrice), "The price of an item in the list can't be typed. Use a discount.");
            }

            if (line.ProductId is not null && request.Offline is not null
                && (EndpointHelpers.TrimOrNull(line.Name) is not { Length: <= MaxKeptName } || !IsMoney(line.UnitPrice)))
            {
                return EndpointHelpers.Invalid(nameof(line.UnitPrice), "A sale made without internet says what each item was called and cost.");
            }

            if (line.TaxRatePercent is { } rate && (request.Offline is null || rate is < 0 or > 100 || decimal.Round(rate, 2) != rate))
            {
                return EndpointHelpers.Invalid(nameof(line.TaxRatePercent), "Only a sale made without internet says its GST rate, from 0 to 100.");
            }

            if (BadDiscount(line.Discount))
            {
                return EndpointHelpers.Invalid(nameof(line.Discount), "A discount is in rupees or in percent.");
            }
        }

        if (BadDiscount(request.Discount))
        {
            return EndpointHelpers.Invalid(nameof(request.Discount), "A discount is in rupees or in percent.");
        }

        if (request.Payments is not { Count: <= MaxPayments } || request.Payments.Any(p =>
                !Methods.Contains(p.Method) || !IsMoney(p.Amount) || p.Amount <= 0
                || (p.CashGiven is not null && (p.Method != "cash" || !IsMoney(p.CashGiven) || p.CashGiven < p.Amount))
                || p.Reference is { Length: > OrderPayments.MaxReference }
                || (p.QrId is not null && p.Method != "upi"))
            || request.Payments.Where(p => p.QrId is not null).GroupBy(p => p.QrId).Any(g => g.Count() > 1))
        {
            return EndpointHelpers.Invalid(nameof(request.Payments), "Each payment is cash, upi or card, with an amount above zero.");
        }

        if (request.Customer is { Id: null } customer
            && (WhatsAppNumbers.Normalize(customer.Phone) is null || customer.Name is { Length: > MaxName }))
        {
            return EndpointHelpers.Invalid(nameof(request.Customer), "Enter the customer's whole phone number.");
        }

        if (request.BillCode is { } code && !CodePattern().IsMatch(code))
        {
            return EndpointHelpers.Invalid(nameof(request.BillCode), "The bill's address isn't right.");
        }

        return PosBillNumber.Parse(request.BillNumber) is null
            ? EndpointHelpers.Invalid(nameof(request.BillNumber), "The bill number isn't right.")
            : null;

        static bool IsMoney(decimal? value) => value is { } amount && amount is >= 0 and <= MostMoney && decimal.Round(amount, 2) == amount;

        static bool BadDiscount(PosDiscountRequest? discount) => discount is not null
            && (discount.Amount is null == discount.Percent is null
                || (discount.Amount is not null && !IsMoney(discount.Amount))
                || discount.Percent is < 0 or > 100);
    }

    /// <returns>The answer, and the shop when this is a sale that wasn't there before.</returns>
    public static async Task<(IResult Answer, Guid? NewAt)> SellAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid deviceId,
        Guid counterId,
        int longestUnlockHours,
        PosSaleRequest request,
        CancellationToken cancellationToken)
    {
        await WaitForSameSaleAsync(conn, tx, request.Id, cancellationToken);

        // A device that was set up at another counter since may send again what it sold at the one before.
        var isOffline = request.Offline is not null;
        if (await AlreadySoldAsync(conn, tx, organizationId, isOffline ? null : counterId, request.Id, cancellationToken) is { } already)
        {
            return (already, null);
        }

        if (request.Offline is { } offline)
        {
            return await SellOfflineAsync(conn, tx, organizationId, deviceId, counterId, longestUnlockHours, request, offline, cancellationToken);
        }

        if ((await PosShop.LoadAsync(conn, tx, organizationId, counterId, cancellationToken)).SingleOrDefault() is not { } shop)
        {
            return (Results.Unauthorized(), null);
        }

        if (shop.Missing.Count > 0)
        {
            return (NotReady(shop), null);
        }

        if (await SellerAsync(conn, tx, organizationId, deviceId, request.UnlockId, longestUnlockHours, cancellationToken) is not { } seller)
        {
            return (PosProblems.Refused("locked", "The POS is locked", "Enter your PIN again. The bill is still there."), null);
        }

        var (lineProblem, lines) = await LinesAsync(conn, tx, shop, request, cancellationToken);
        if (lineProblem is not null)
        {
            return (lineProblem, null);
        }

        var totals = PosBill.Total(lines, Discount(request.Discount));
        if (request.ExpectedTotal != totals.Total)
        {
            return (PosProblems.Conflict(
                "total_changed",
                "The total has changed",
                $"The total is now {EndpointHelpers.MoneyText(totals.Total, shop.Currency)}. A price or an offer changed.",
                ("total", totals.Total)), null);
        }

        if (!seller.IsManager
            && !totals.IsWithin(shop.SellerDiscountPercent)
            && !await IsApprovedAsync(conn, tx, organizationId, deviceId, request.Id, totals.Discount, cancellationToken))
        {
            return (PosProblems.Refused(
                "approval_needed",
                "A manager is needed",
                $"{EndpointHelpers.MoneyText(totals.Discount, shop.Currency)} off is more than a seller can give. A manager has to approve it.",
                ("discount", totals.Discount)), null);
        }

        var paid = request.Payments!.Sum(p => p.Amount!.Value);
        if (paid != totals.Total)
        {
            return (PosProblems.Conflict(
                "not_paid",
                "The payments don't add up",
                $"They come to {EndpointHelpers.MoneyText(paid, shop.Currency)}, and the bill is {EndpointHelpers.MoneyText(totals.Total, shop.Currency)}.",
                ("left", totals.Total - paid)), null);
        }

        // From here the counter waits for this sale, so its numbers have no gap.
        var number = PosBillNumber.Parse(request.BillNumber)!;
        var (next, taken) = number.Prefix == shop.BillPrefix && number.Year == shop.BillYear
            ? await TakeNumberAsync(conn, tx, shop, number, cancellationToken)
            : (shop.NextBill, false);
        if (!taken)
        {
            return (PosProblems.Conflict(
                "bill_number",
                "That bill number is used",
                "The next bill number at this counter is another one.",
                ("nextBillNumber", new PosBillNumber(shop.BillPrefix, shop.BillYear, next).Shown)), null);
        }

        if (await PosCustomers.ForSaleAsync(conn, tx, shop, request.Customer, cancellationToken) is not { } customer)
        {
            return (PosProblems.Conflict("customer_gone", "That customer isn't there", "Find them again by their phone number."), null);
        }

        // Last, because it takes the money off its QR. Anything that's refused after this undoes that too.
        var (qrs, unpaid) = await TakeQrsAsync(conn, tx, shop, request, cancellationToken);
        if (unpaid.Count > 0)
        {
            return (PosProblems.Conflict(
                "upi_not_paid",
                "The UPI payment isn't there",
                $"Razorpay hasn't got {EndpointHelpers.MoneyText(unpaid[0].Amount!.Value, shop.Currency)}. Check the customer's phone.",
                ("qrId", unpaid[0].QrId)), null);
        }

        return await SaveAsync(conn, tx, shop, request, number, totals, lines, seller, customer, null, qrs, cancellationToken);
    }

    /// <summary>The money on the Razorpay QRs this sale says it was paid with, and the payments that Razorpay knows nothing of.</summary>
    private static async Task<(IReadOnlyDictionary<Guid, PosUpiQr> Qrs, IReadOnlyList<PosSalePayment> Unpaid)> TakeQrsAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PosShop shop, PosSaleRequest request, CancellationToken cancellationToken)
    {
        var taken = new Dictionary<Guid, PosUpiQr>();
        var unpaid = new List<PosSalePayment>();
        foreach (var payment in request.Payments!.Where(p => p.QrId is not null))
        {
            if (await PosUpiQrs.TakeAsync(conn, tx, shop.OrganizationId, payment.QrId!.Value, request.Id, payment.Amount!.Value, cancellationToken) is { } qr)
            {
                taken[qr.Id] = qr;
            }
            else
            {
                unpaid.Add(payment);
            }
        }

        return (taken, unpaid);
    }

    /// <summary>
    /// A sale made while there was no internet. It's saved at the time it was sold, at the price the customer paid, with
    /// the next number of that day's tax year. What's different by now goes in a note for the owner.
    /// </summary>
    private static async Task<(IResult Answer, Guid? NewAt)> SellOfflineAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        Guid organizationId,
        Guid deviceId,
        Guid counterId,
        int longestUnlockHours,
        PosSaleRequest request,
        PosOfflineSale offline,
        CancellationToken cancellationToken)
    {
        if (await OfflineSellerAsync(conn, tx, organizationId, deviceId, offline, longestUnlockHours, cancellationToken) is not { } sold)
        {
            return (EndpointHelpers.Invalid(nameof(offline.StaffId), "Say who sold it."), null);
        }

        var (seller, soldAt, isOddDate) = sold;

        if ((await PosShop.LoadAsync(conn, tx, organizationId, counterId, cancellationToken, soldAt)).SingleOrDefault() is not { } shop)
        {
            return (Results.Unauthorized(), null);
        }

        // Whoever sold it may have been taken off the list since, and that's no reason to lose the sale.
        if (shop.Missing.Any(missing => missing != PosMissing.Staff))
        {
            return (NotReady(shop), null);
        }

        var (lines, notes) = await OfflineLinesAsync(conn, tx, shop, request, cancellationToken);
        var totals = PosBill.Total(lines, Discount(request.Discount));
        if (request.ExpectedTotal != totals.Total || request.Payments!.Sum(p => p.Amount!.Value) != totals.Total)
        {
            return (EndpointHelpers.Invalid(
                nameof(request.ExpectedTotal), $"The bill comes to {EndpointHelpers.MoneyText(totals.Total, shop.Currency)}, and that isn't what was paid."), null);
        }

        if (!seller.IsManager
            && !totals.IsWithin(shop.SellerDiscountPercent)
            && !await IsApprovedAsync(conn, tx, organizationId, null, request.Id, totals.Discount, cancellationToken))
        {
            notes.Add(new PosOfflineNote(PosOfflineNote.Discount, Amount: totals.Discount));
        }

        if (isOddDate)
        {
            notes.Add(new PosOfflineNote(PosOfflineNote.Date, Was: offline.SoldAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        }

        // The counter waits here. Another device may have used the number since, and a bill keeps its place in the series.
        var wanted = PosBillNumber.Parse(request.BillNumber)!;
        var isSeries = wanted.Prefix == shop.BillPrefix && wanted.Year == shop.BillYear;
        var (next, taken) = await TakeNumberAsync(conn, tx, shop, isSeries ? wanted : wanted with { Year = shop.BillYear, Number = 0 }, cancellationToken);
        if (!taken)
        {
            await TakeNumberAsync(conn, tx, shop, new PosBillNumber(shop.BillPrefix, shop.BillYear, next), cancellationToken);
            notes.Add(new PosOfflineNote(PosOfflineNote.BillNumber, Was: wanted.Shown));
        }

        // Someone they picked who is gone by now is found again by their number, or added.
        var customer = await PosCustomers.ForSaleAsync(conn, tx, shop, request.Customer, cancellationToken)
            ?? await PosCustomers.ForSaleAsync(
                conn, tx, shop, WhatsAppNumbers.Normalize(request.Customer?.Phone) is null ? null : request.Customer! with { Id = null }, cancellationToken);

        // Staff saw the customer pay. When Razorpay doesn't know of it, the sale is still saved, and the owner can look for the money.
        var (qrs, unpaid) = await TakeQrsAsync(conn, tx, shop, request, cancellationToken);
        notes.AddRange(unpaid.Select(p => new PosOfflineNote(PosOfflineNote.Upi, Amount: p.Amount)));

        var saved = await SaveAsync(
            conn, tx, shop, request, new PosBillNumber(shop.BillPrefix, shop.BillYear, next), totals, lines, seller, customer!.Value, soldAt, qrs,
            cancellationToken);

        await using var mark = EndpointHelpers.Sql(conn, tx, """
            insert into public.pos_offline_sales (sales_order_id, organization_id, device_id, sold_at, notes)
            values (@id, @org_id, @device_id, @sold_at, @notes)
            """);
        mark.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, request.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
            .AddTyped("sold_at", NpgsqlDbType.TimestampTz, soldAt)
            .AddTyped("notes", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(notes, Json));
        await mark.ExecuteNonQueryAsync(cancellationToken);
        return saved;
    }

    private static IResult NotReady(PosShop shop) => PosProblems.Conflict(
        "not_ready", "This counter isn't ready", "The owner has something to fill in under Settings, POS.", ("missing", shop.Missing));

    /// <summary>The order, its bill and its payments.</summary>
    /// <param name="soldAt">When it was sold without internet. Null for now.</param>
    /// <param name="qrs">The Razorpay QRs that paid for it. Their money is this sale's already.</param>
    private static async Task<(IResult Answer, Guid? NewAt)> SaveAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PosShop shop,
        PosSaleRequest request,
        PosBillNumber number,
        PosTotals totals,
        IReadOnlyList<PosLine> lines,
        PosPerson seller,
        (Guid Id, string Name, string? Phone) customer,
        DateTimeOffset? soldAt,
        IReadOnlyDictionary<Guid, PosUpiQr> qrs,
        CancellationToken cancellationToken)
    {
        await SaveOrderAsync(conn, tx, shop, request, number, totals, seller, customer, soldAt, cancellationToken);
        await SaveBillAsync(conn, tx, shop, request, number, totals, lines, customer, cancellationToken);
        foreach (var payment in request.Payments!)
        {
            var qr = payment.QrId is { } id ? qrs.GetValueOrDefault(id) : null;
            await OrderPayments.SavePaymentAsync(
                conn, tx, shop.OrganizationId, request.Id, payment.Method!, payment.Amount!.Value,
                qr is not null ? (qr.GatewayLive ? "Paid at the counter with Razorpay" : "Test payment at the counter with Razorpay")
                : EndpointHelpers.TrimOrNull(payment.Reference) is { } reference ? $"Ref {reference}"
                : null,
                userId: null, payment.CashGiven, cancellationToken, soldAt, qr);
        }

        await PosUpiQrs.FinishSaleAsync(
            conn, tx, shop.OrganizationId, request.Id,
            [.. request.Payments!.Select(p => p.QrId).OfType<Guid>().Where(id => !qrs.ContainsKey(id))], cancellationToken);

        await OrderPayments.RefreshStatusAsync(conn, tx, shop.OrganizationId, request.Id, cancellationToken);
        if (request.Customer?.WantsOffers == true)
        {
            await PosCustomers.SaveYesToOffersAsync(conn, tx, shop.OrganizationId, customer.Id, soldAt, cancellationToken);
        }

        return (Results.Ok(await LoadAsync(conn, tx, shop.OrganizationId, request.Id, cancellationToken)), shop.FacilityId);
    }

    /// <summary>
    /// The same sale, sent twice at once, waits here for the first one to be saved. It's a step of its own, because what
    /// comes after it has to see that one.
    /// </summary>
    private static async Task WaitForSameSaleAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid saleId, CancellationToken cancellationToken)
    {
        await using var wait = EndpointHelpers.Sql(conn, tx, "select pg_advisory_xact_lock(hashtextextended('pos_sale:' || @id, 0))");
        wait.Parameters.AddTyped("id", NpgsqlDbType.Text, saleId.ToString());
        await wait.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The answer it had the first time. An id that belongs to something else is refused, and says nothing about it.</summary>
    /// <param name="counterId">Where it has to have been sold. Null for any counter of the brand.</param>
    private static async Task<IResult?> AlreadySoldAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid? counterId, Guid saleId, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx,
            """
            select organization_id = @org_id and pos_counter_id is not null and pos_counter_id = coalesce(@counter_id, pos_counter_id)
            from public.sales_orders where id = @id
            """);
        find.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, saleId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, counterId);
        return await find.ExecuteScalarAsync(cancellationToken) switch
        {
            true => Results.Ok(await LoadAsync(conn, tx, organizationId, saleId, cancellationToken)),
            false => PosProblems.Conflict("sale_id", "Start this sale again", "That sale id is already used."),
            _ => null,
        };
    }

    /// <summary>Who opened this device with their PIN. Null when it's locked.</summary>
    internal static async Task<PosPerson?> SellerAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid deviceId, Guid unlockId, int longestHours, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select s.id, s.name, s.kind
            from public.pos_unlocks u
            join public.pos_staff s on s.id = u.staff_id and s.organization_id = u.organization_id
            where u.id = @id and u.device_id = @device_id and u.organization_id = @org_id
              and u.ended_at is null and u.started_at > now() - make_interval(hours => @hours) and s.archived_at is null
            """);
        find.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, unlockId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("hours", NpgsqlDbType.Integer, longestHours);
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new PosPerson(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2))
            : null;
    }

    /// <summary>
    /// Who sold it without internet, and when. Their PIN was checked by the device, so a manager only counts as one here
    /// when we had checked it too: they had this device open when the internet dropped. A clock that's ahead can't put a
    /// sale in the future, and one that lost its date can't put it years back.
    /// </summary>
    private static async Task<(PosPerson Seller, DateTimeOffset SoldAt, bool IsOddDate)?> OfflineSellerAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid deviceId, PosOfflineSale offline, int longestHours, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select s.id, s.name,
                   case when s.kind = 'manager' and not exists (
                       select 1 from public.pos_unlocks u
                       where u.staff_id = s.id and u.organization_id = s.organization_id and u.device_id = @device_id
                         and @sold_at between u.started_at - interval '1 minute' and u.started_at + make_interval(hours => @hours)
                         and (u.ended_at is null or u.ended_at > @sold_at - interval '1 minute')) then 'seller' else s.kind end,
                   case when @sold_at < now() - interval '1 year' then now() else least(@sold_at, now()) end,
                   @sold_at < now() - interval '7 days' or @sold_at > now() + interval '10 minutes'
            from public.pos_staff s where s.id = @id and s.organization_id = @org_id
            """);
        find.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, offline.StaffId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
            .AddTyped("hours", NpgsqlDbType.Integer, longestHours)
            .AddTyped("sold_at", NpgsqlDbType.TimestampTz, offline.SoldAt.ToUniversalTime());
        await using var reader = await find.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? (new PosPerson(reader.GetGuid(0), reader.GetString(1).Trim(), reader.GetString(2)), reader.GetFieldValue<DateTimeOffset>(3), reader.GetBoolean(4))
            : null;
    }

    /// <param name="deviceId">Where the manager agreed. Null for any device of the brand.</param>
    private static async Task<bool> IsApprovedAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid? deviceId, Guid saleId, decimal discount, CancellationToken cancellationToken)
    {
        await using var find = EndpointHelpers.Sql(conn, tx, """
            select exists (
                select 1 from public.pos_approvals a
                where a.sale_id = @sale_id and a.device_id = coalesce(@device_id, a.device_id) and a.organization_id = @org_id
                  and a.kind = 'discount' and a.amount >= @discount)
            """);
        find.Parameters
            .AddTyped("sale_id", NpgsqlDbType.Uuid, saleId)
            .AddTyped("device_id", NpgsqlDbType.Uuid, deviceId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("discount", NpgsqlDbType.Numeric, discount);
        return await find.ExecuteScalarAsync(cancellationToken) is true;
    }

    /// <summary>Each item at today's price. The device never says what something in the list costs.</summary>
    private static async Task<(IResult? Problem, IReadOnlyList<PosLine> Lines)> LinesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PosShop shop, PosSaleRequest request, CancellationToken cancellationToken)
    {
        var products = await OrderPlacement.ProductsAsync(
            conn, tx, shop.OrganizationId, request.Lines!.Select(l => l.ProductId).OfType<Guid>(), shop.Today, cancellationToken, withLoose: true);
        var lines = new List<PosLine>();
        foreach (var line in request.Lines!)
        {
            if (line.ProductId is not { } productId)
            {
                lines.Add(new PosLine(
                    null, line.Name!.Trim(), string.Empty, null, line.Quantity, line.UnitPrice!.Value,
                    PosBill.RateFor(shop.GstType, shop.DefaultTaxRate), Discount(line.Discount)));
                continue;
            }

            if (!products.TryGetValue(productId, out var product) || !product.IsActive || product.Currency.Trim() != shop.Currency)
            {
                return (PosProblems.Conflict(
                    "product_gone",
                    "An item can't be sold",
                    product is null ? "An item on the bill isn't in the list any more. Take it off." : $"{product.Name.Trim()} isn't for sale any more. Take it off.",
                    ("productId", productId)), []);
            }

            // It was changed between packs and loose while it was on the bill, so 2 would be two packs or 2 g.
            if (product.LooseUnit != line.Unit)
            {
                return (PosProblems.Conflict(
                    "product_gone",
                    "An item can't be sold",
                    $"{product.Name.Trim()} is sold {(product.LooseUnit is null ? "in packs" : product.LooseUnit == "g" ? "by weight" : "by the litre")} now. Take it off and add it again.",
                    ("productId", productId)), []);
            }

            lines.Add(new PosLine(
                productId,
                product.Name.Trim(),
                product.Sku.Trim(),
                product.Hsn,
                line.Quantity,
                OrderAmounts.PerUnit(
                    PosBill.CounterPrice(product.PriceToday ?? product.UnitPrice, product.TaxRatePercent, product.PriceIncludesTax, shop.GstType),
                    line.Unit),
                PosBill.RateFor(shop.GstType, product.TaxRatePercent),
                Discount(line.Discount),
                line.Unit));
        }

        return (null, lines);
    }

    /// <summary>Each item at the price the customer paid, with the GST it had then, and what's different about it now.</summary>
    private static async Task<(IReadOnlyList<PosLine> Lines, List<PosOfflineNote> Notes)> OfflineLinesAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PosShop shop, PosSaleRequest request, CancellationToken cancellationToken)
    {
        // At the prices of the day it was sold, so an offer that ended since isn't a difference.
        var products = await OrderPlacement.ProductsAsync(
            conn, tx, shop.OrganizationId, request.Lines!.Select(l => l.ProductId).OfType<Guid>(), shop.Today, cancellationToken, withLoose: true);
        var lines = new List<PosLine>();
        var notes = new List<PosOfflineNote>();
        foreach (var line in request.Lines!)
        {
            var (name, paid) = (line.Name!.Trim(), line.UnitPrice!.Value);
            // One that changed between packs and loose since isn't what was sold any more, so it's kept the same way as one that's gone.
            if (line.ProductId is not { } productId || !products.TryGetValue(productId, out var product) || product.LooseUnit != line.Unit)
            {
                if (line.ProductId is not null)
                {
                    notes.Add(new PosOfflineNote(PosOfflineNote.Gone, name));
                }

                lines.Add(new PosLine(
                    null, Short(name), string.Empty, null, line.Quantity, OrderAmounts.PerUnit(paid, line.Unit),
                    PosBill.RateFor(shop.GstType, line.TaxRatePercent ?? shop.DefaultTaxRate), Discount(line.Discount), line.Unit));
                continue;
            }

            var rate = line.TaxRatePercent ?? product.TaxRatePercent;
            if (PosBill.RateFor(shop.GstType, rate) != PosBill.RateFor(shop.GstType, product.TaxRatePercent))
            {
                notes.Add(new PosOfflineNote(PosOfflineNote.Tax, name, Paid: rate, Now: product.TaxRatePercent));
            }

            var now = PosBill.CounterPrice(product.PriceToday ?? product.UnitPrice, product.TaxRatePercent, product.PriceIncludesTax, shop.GstType);
            if (!product.IsActive)
            {
                notes.Add(new PosOfflineNote(PosOfflineNote.Gone, name));
            }
            else if (now != paid)
            {
                notes.Add(new PosOfflineNote(PosOfflineNote.Price, name, Paid: paid, Now: now, Unit: line.Unit));
            }

            lines.Add(new PosLine(
                productId, product.Name.Trim(), product.Sku.Trim(), product.Hsn, line.Quantity, OrderAmounts.PerUnit(paid, line.Unit),
                PosBill.RateFor(shop.GstType, rate), Discount(line.Discount), line.Unit));
        }

        return (lines, notes);

        // The size is at the end, so a name that's too long loses its middle.
        static string Short(string name) =>
            name.Length <= MaxLineName ? name : $"{name[..70].TrimEnd()} ... {name[^70..].TrimStart()}";
    }

    private static PosDiscount? Discount(PosDiscountRequest? discount) =>
        discount is null ? null : new PosDiscount(discount.Amount, discount.Percent);

    private static async Task<(int Next, bool Taken)> TakeNumberAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, PosShop shop, PosBillNumber number, CancellationToken cancellationToken)
    {
        await using var take = EndpointHelpers.Sql(conn, tx,
            "select next_number, taken from private.take_pos_bill_number(@org_id, @counter_id, @year, @number)");
        take.Parameters
            .AddTyped("org_id", NpgsqlDbType.Uuid, shop.OrganizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, shop.CounterId)
            .AddTyped("year", NpgsqlDbType.Text, number.Year)
            .AddTyped("number", NpgsqlDbType.Integer, number.Number);
        await using var reader = await take.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt32(0), reader.GetBoolean(1));
    }

    /// <summary>
    /// Stock leaves when an order becomes delivered, so it's saved as confirmed and delivered at once. An item that
    /// shows none left still goes: it's in the customer's hand, so the count was wrong.
    /// </summary>
    private static async Task SaveOrderAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PosShop shop,
        PosSaleRequest request,
        PosBillNumber number,
        PosTotals totals,
        PosPerson seller,
        (Guid Id, string Name, string? Phone) customer,
        DateTimeOffset? soldAt,
        CancellationToken cancellationToken)
    {
        var priced = OrderPlacement.Total(totals.Lines, 0m);
        await OrderPlacement.SaveAsync(conn, tx, new NewOrder
        {
            Id = request.Id,
            OrganizationId = shop.OrganizationId,
            FacilityId = shop.FacilityId,
            CustomerId = customer.Id,
            NumberPrefix = OrderNumbers.Farm,
            Number = number.ToString(),
            Channel = OrderSources.Pos,
            Status = SalesOrderStatus.Confirmed,
            PaymentStatus = totals.Total == 0m ? OrderPaymentStatus.Paid : OrderPaymentStatus.Pending,
            PaymentMethod = "by_hand",
            OrderDate = shop.Today,
            DeliveryDate = shop.Today,
            Currency = shop.Currency,
            Address = new OrderAddress(
                customer.Name, customer.Phone, null, shop.Line1!, shop.Line2, shop.City!, shop.State, shop.PostalCode!, shop.CountryCode, null),
            Priced = priced with { Header = priced.Header with { Total = totals.Total } },
        }, cancellationToken);

        await using var hand = EndpointHelpers.Sql(conn, tx, """
            update public.sales_orders
            set status = 'delivered', delivered_at = coalesce(@sold_at, now()), confirmed_at = coalesce(@sold_at, confirmed_at),
                created_at = coalesce(@sold_at, created_at), pos_counter_id = @counter_id, pos_staff_id = @staff_id, rounded_off = @rounded
            where id = @id and organization_id = @org_id
            """);
        hand.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, request.Id)
            .AddTyped("org_id", NpgsqlDbType.Uuid, shop.OrganizationId)
            .AddTyped("counter_id", NpgsqlDbType.Uuid, shop.CounterId)
            .AddTyped("staff_id", NpgsqlDbType.Uuid, seller.Id)
            .AddTyped("rounded", NpgsqlDbType.Numeric, totals.RoundedOff)
            .AddTyped("sold_at", NpgsqlDbType.TimestampTz, soldAt);
        await hand.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>
    /// The bill, given out before the payments are saved, because each payment looks for the bill it pays. It keeps the
    /// shop's details as they are now, so it says the same thing if they change.
    /// </summary>
    private static async Task SaveBillAsync(
        NpgsqlConnection conn,
        NpgsqlTransaction tx,
        PosShop shop,
        PosSaleRequest request,
        PosBillNumber number,
        PosTotals totals,
        IReadOnlyList<PosLine> lines,
        (Guid Id, string Name, string? Phone) customer,
        CancellationToken cancellationToken)
    {
        var stateCode = Gstin.StateCode(shop.BillGstin);
        var seller = new BillSeller(
            shop.Brand, shop.ShopName, shop.CounterName, shop.Line1!, shop.Line2, shop.City!, shop.State, stateCode, shop.PostalCode!,
            shop.CountryCode, shop.Phone, shop.BillGstin, shop.Fssai, shop.LogoUrl, shop.GstType, shop.LegalName);

        await using var save = EndpointHelpers.Sql(conn, tx, """
            insert into public.invoices (
                id, organization_id, facility_id, customer_id, sales_order_id, invoice_number, status, invoice_date, due_date, currency,
                subtotal_amount, discount_amount, tax_amount, total_amount, rounded_off, bill_type, seller, public_code,
                billing_name, billing_address_line1, billing_city, billing_state_province, billing_postal_code, billing_country)
            values (
                @id, @org_id, @facility_id, @customer_id, @order_id, @number, 'draft', @today, @today, @currency,
                @subtotal, @discount, @tax, @total, @rounded, @bill_type, @seller,
                case when exists (select 1 from public.invoices where public_code = @wanted_code) then @code else coalesce(@wanted_code, @code) end,
                @name, '', '', @state, '', @country);

            insert into public.invoice_lines (
                organization_id, invoice_id, sales_order_line_id, product_id, line_number, description, quantity, unit, unit_price,
                discount_percent, tax_rate_percent, price_includes_tax, hsn_sac_code)
            select l.organization_id, @id, l.id, l.product_id, l.line_number, l.product_name, l.quantity_ordered, l.unit, l.unit_price,
                   l.discount_percent, l.tax_rate_percent, l.price_includes_tax, (@hsn::text[])[l.line_number]
            from public.sales_order_lines l
            where l.sales_order_id = @order_id and l.organization_id = @org_id;

            insert into public.invoice_taxes (organization_id, invoice_id, tax_rate_percent, taxable_amount, cgst_amount, sgst_amount)
            select @org_id, @id, g.rate, g.taxable, g.cgst, g.sgst
            from unnest(@rates::numeric[], @taxables::numeric[], @cgsts::numeric[], @sgsts::numeric[]) as g(rate, taxable, cgst, sgst)
            where @has_gst;

            -- Nothing to pay is paid. Otherwise the payments that follow say so.
            update public.invoices
            set status = case when total_amount = 0 then 'paid' else 'issued' end::public.invoice_status,
                paid_at = case when total_amount = 0 then now() end
            where id = @id and organization_id = @org_id;
            """);
        save.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, Guid.NewGuid())
            .AddTyped("org_id", NpgsqlDbType.Uuid, shop.OrganizationId)
            .AddTyped("facility_id", NpgsqlDbType.Uuid, shop.FacilityId)
            .AddTyped("customer_id", NpgsqlDbType.Uuid, customer.Id)
            .AddTyped("order_id", NpgsqlDbType.Uuid, request.Id)
            .AddTyped("number", NpgsqlDbType.Varchar, number.ToString())
            .AddTyped("today", NpgsqlDbType.Date, shop.Today)
            .AddTyped("currency", NpgsqlDbType.Text, shop.Currency)
            .AddTyped("subtotal", NpgsqlDbType.Numeric, totals.Gross - totals.Tax)
            .AddTyped("discount", NpgsqlDbType.Numeric, totals.Discount)
            .AddTyped("tax", NpgsqlDbType.Numeric, totals.Tax)
            .AddTyped("total", NpgsqlDbType.Numeric, totals.Total)
            .AddTyped("rounded", NpgsqlDbType.Numeric, totals.RoundedOff)
            .AddTyped("bill_type", NpgsqlDbType.Text, BillTypes.For(shop.GstType!, lines.Select(l => l.TaxRatePercent).ToList()))
            .AddTyped("seller", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(seller, Json))
            .AddTyped("wanted_code", NpgsqlDbType.Text, request.BillCode)
            .AddTyped("code", NpgsqlDbType.Text, RandomNumberGenerator.GetString(CodeAlphabet, CodeLength))
            .AddTyped("name", NpgsqlDbType.Varchar, customer.Name)
            .AddTyped("state", NpgsqlDbType.Varchar, shop.State)
            .AddTyped("country", NpgsqlDbType.Text, shop.CountryCode)
            .AddTyped("hsn", NpgsqlDbType.Array | NpgsqlDbType.Text, lines.Select(l => l.Hsn).ToArray())
            .AddTyped("has_gst", NpgsqlDbType.Boolean, shop.GstType == GstTypes.Registered)
            .AddTyped("rates", NpgsqlDbType.Array | NpgsqlDbType.Numeric, totals.Gst.Select(g => g.TaxRatePercent).ToArray())
            .AddTyped("taxables", NpgsqlDbType.Array | NpgsqlDbType.Numeric, totals.Gst.Select(g => g.Taxable).ToArray())
            .AddTyped("cgsts", NpgsqlDbType.Array | NpgsqlDbType.Numeric, totals.Gst.Select(g => g.Cgst).ToArray())
            .AddTyped("sgsts", NpgsqlDbType.Array | NpgsqlDbType.Numeric, totals.Gst.Select(g => g.Sgst).ToArray());
        await save.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A sale as it was saved, so the first answer and every one after it are the same.</summary>
    private static async Task<PosSaleResponse> LoadAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid organizationId, Guid saleId, CancellationToken cancellationToken)
    {
        await using var command = EndpointHelpers.Sql(conn, tx, """
            select o.id, i.invoice_number, i.public_code, i.bill_type, i.total_amount, i.rounded_off, i.discount_amount, i.tax_amount,
                   btrim(i.currency), s.name, o.created_at, c.id, c.name, o.delivery_phone, c.account_number is not distinct from @walk_in,
                   k.bill_prefix, b.fiscal_year, b.last_number + 1
            from public.sales_orders o
            join public.invoices i on i.sales_order_id = o.id and i.organization_id = o.organization_id and i.public_code is not null
            join public.pos_staff s on s.id = o.pos_staff_id and s.organization_id = o.organization_id
            join public.pos_counters k on k.id = o.pos_counter_id and k.organization_id = o.organization_id
            join public.customers c on c.id = o.customer_id and c.organization_id = o.organization_id
            join public.pos_bill_series b on b.counter_id = k.id and b.organization_id = k.organization_id
                and b.fiscal_year = split_part(i.invoice_number, '-', 2)
            where o.id = @id and o.organization_id = @org_id;

            select payment_method::text, amount, cash_given from public.payments
            where sales_order_id = @id and organization_id = @org_id
            order by created_at, id;
            """);
        command.Parameters
            .AddTyped("id", NpgsqlDbType.Uuid, saleId)
            .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
            .AddTyped("walk_in", NpgsqlDbType.Text, PosCustomers.WalkInAccount);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var sale = new PosSaleResponse(
            reader.GetGuid(0),
            reader.GetString(1).ToUpperInvariant(),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(8),
            reader.GetDecimal(4),
            reader.GetDecimal(5),
            reader.GetDecimal(6),
            reader.GetDecimal(7),
            reader.GetString(9).Trim(),
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetBoolean(14)
                ? null
                : new PosSoldTo(reader.GetGuid(11), reader.GetString(12).Trim(), reader.IsDBNull(13) ? null : reader.GetString(13)),
            [],
            new PosBillNumber(reader.GetString(15), reader.GetString(16), reader.GetInt32(17)).Shown);
        await reader.NextResultAsync(cancellationToken);
        return sale with { Payments = await ReadPaymentsAsync(reader, cancellationToken) };
    }

    [GeneratedRegex("^[A-Za-z0-9]{22,40}$")]
    private static partial Regex CodePattern();

    /// <summary>Reads rows of how it was paid, how much, and the cash they handed over.</summary>
    internal static async Task<List<PosPaid>> ReadPaymentsAsync(NpgsqlDataReader reader, CancellationToken cancellationToken)
    {
        var payments = new List<PosPaid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var given = reader.IsDBNull(2) ? (decimal?)null : reader.GetDecimal(2);
            payments.Add(new PosPaid(OrderPayments.MethodCode(reader.GetString(0)), reader.GetDecimal(1), given, given - reader.GetDecimal(1)));
        }

        return payments;
    }
}

/// <summary>A sale the device has added up and been paid for.</summary>
public sealed record PosSaleRequest
{
    /// <summary>Made by the device. Sending the same one again gives the same sale, never a second one.</summary>
    public Guid Id { get; init; }

    /// <summary>The next number at this counter. A number that isn't next is refused with <c>bill_number</c> and the right one.</summary>
    public string? BillNumber { get; init; }

    /// <summary>From unlocking with a PIN. It's how the server knows who sold it.</summary>
    public Guid UnlockId { get; init; }

    public IReadOnlyList<PosSaleLine>? Lines { get; init; }

    /// <summary>Off the whole bill, after what came off each item.</summary>
    public PosDiscountRequest? Discount { get; init; }

    /// <summary>Null for a walk-in.</summary>
    public PosSaleCustomer? Customer { get; init; }

    /// <summary>They have to add up to the total.</summary>
    public IReadOnlyList<PosSalePayment>? Payments { get; init; }

    /// <summary>The total staff saw. Another total is refused with <c>total_changed</c>, so nobody pays a price they weren't told.</summary>
    public decimal? ExpectedTotal { get; init; }

    /// <summary>
    /// The part of the bill's web address that can't be guessed: 22 letters and numbers the device makes at random, so the
    /// QR it shows is right even before the sale reaches us. Without one, the server makes it.
    /// </summary>
    public string? BillCode { get; init; }

    /// <summary>
    /// Set for a sale made without internet, or whose first try got no answer. Each item then carries the name and price
    /// the customer was told, and the sale is saved at those.
    /// </summary>
    public PosOfflineSale? Offline { get; init; }
}

/// <param name="StaffId">Who sold it. The device checked their PIN.</param>
/// <param name="SoldAt">When the customer paid. The order and its bill have that day.</param>
public sealed record PosOfflineSale(Guid StaffId, DateTimeOffset SoldAt);

/// <summary>Something the owner should know about a sale made without internet. Kept in <c>pos_offline_sales.notes</c>.</summary>
/// <param name="Kind">
/// price (<paramref name="Item"/> cost <paramref name="Now"/> by the time it was saved, and the customer paid
/// <paramref name="Paid"/>), tax (its GST was <paramref name="Paid"/> percent, as on the bill, and was <paramref name="Now"/> by
/// then), gone (it wasn't for sale any more), discount (<paramref name="Amount"/> off is over the limit and no manager
/// agreed), bill_number (the device had given out <paramref name="Was"/>), date (the device said it was sold at
/// <paramref name="Was"/>, which is long ago or still to come) or upi (staff said the customer paid <paramref name="Amount"/>
/// on a Razorpay QR, and Razorpay didn't have it when the sale was saved).
/// </param>
/// <param name="Unit">g or ml when the item is weighed. Its prices are then for a kg or a litre.</param>
public sealed record PosOfflineNote(
    string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Item = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Paid = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Now = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] decimal? Amount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Was = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Unit = null)
{
    public const string Price = "price";
    public const string Tax = "tax";
    public const string Gone = "gone";
    public const string Discount = "discount";
    public const string BillNumber = "bill_number";
    public const string Date = "date";
    public const string Upi = "upi";
}

/// <param name="ProductId">Null for an item that isn't in the list, which then needs a name and a price.</param>
/// <param name="Quantity">How many, or how many grams or millilitres when it has a <paramref name="Unit"/>.</param>
/// <param name="UnitPrice">
/// Only for an item that isn't in the list, or in a sale made without internet. With GST in it, and for a kg or a litre when it's weighed.
/// </param>
/// <param name="TaxRatePercent">Only in a sale made without internet: the GST rate when it was sold. Null for today's.</param>
/// <param name="Unit">g or ml for something sold loose, as the list says. Refused with <c>product_gone</c> when that changed.</param>
public sealed record PosSaleLine(
    Guid? ProductId, int Quantity, string? Name = null, decimal? UnitPrice = null, PosDiscountRequest? Discount = null, decimal? TaxRatePercent = null,
    string? Unit = null);

/// <summary>In rupees or in percent, never both.</summary>
public sealed record PosDiscountRequest(decimal? Amount = null, decimal? Percent = null);

/// <param name="Id">Someone found by their number. Otherwise the phone number, and they're added.</param>
/// <param name="WantsOffers">They said yes to offers on WhatsApp. Without it, what they said before stays.</param>
public sealed record PosSaleCustomer(Guid? Id = null, string? Phone = null, string? Name = null, bool WantsOffers = false);

/// <param name="Method">cash, upi or card.</param>
/// <param name="CashGiven">What they handed over, when there's change.</param>
/// <param name="QrId">The Razorpay QR it was paid with. Refused with <c>upi_not_paid</c> when Razorpay hasn't got the money.</param>
public sealed record PosSalePayment(
    string? Method, decimal? Amount, decimal? CashGiven = null, string? Reference = null, Guid? QrId = null);

/// <param name="BillCode">The part of the bill's web address that can't be guessed, for the QR and WhatsApp.</param>
/// <param name="BillType">tax_invoice, bill_of_supply, invoice_cum_bill_of_supply or receipt.</param>
/// <param name="Customer">Null for a walk-in.</param>
/// <param name="NextBillNumber">For the sale after this one.</param>
public sealed record PosSaleResponse(
    Guid Id,
    string BillNumber,
    string BillCode,
    string BillType,
    string Currency,
    decimal Total,
    decimal RoundedOff,
    decimal Discount,
    decimal Tax,
    string SoldBy,
    DateTimeOffset SoldAt,
    PosSoldTo? Customer,
    IReadOnlyList<PosPaid> Payments,
    string NextBillNumber);

public sealed record PosSoldTo(Guid Id, string Name, string? Phone);

/// <param name="Change">What they got back. Null when they didn't hand over more.</param>
/// <param name="PaidOn">Only on a bill.</param>
public sealed record PosPaid(string Method, decimal Amount, decimal? CashGiven, decimal? Change, DateOnly? PaidOn = null);
