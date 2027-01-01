using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static MicroFarmManager.IntegrationTests.Infrastructure.BrandShop;
using static MicroFarmManager.IntegrationTests.Infrastructure.FakeRazorpayClient;
using static MicroFarmManager.IntegrationTests.Infrastructure.PosDesks;

namespace MicroFarmManager.IntegrationTests;

/// <summary>A Razorpay QR at the counter: what's paid on it ends up on one sale or back with the customer, never lost and never twice.</summary>
[Collection(ApiCollection.Name)]
public sealed class PosUpiQrTests(ApiFactory factory)
{
    private const string Qrs = $"{Pos}/upi-qrs";
    private const string Days = "/api/v1/pos-days";

    [IntegrationFact]
    public async Task PaidOnTheQrTheSaleSaysSoByItself()
    {
        var (desk, _) = await ShopAsync("qr-paid");
        var honey = await desk.Brand.ItemAsync("Forest honey", 450m, taxRate: 5m, hsn: "0409");
        Assert.Equal("razorpay", (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).Text("upiBy"));
        await desk.Device.PostExpectingAsync($"{Pos}/days", new { id = Guid.NewGuid(), unlockId = desk.UnlockId, openingCash = 500 }, HttpStatusCode.OK);

        var sale = desk.Sale(desk.NextBill, 900m, [Line(honey, 2)]);
        var qr = await MakeAsync(desk, sale, 500m);
        Assert.Equal(("open", 500m, true), (qr.Text("status"), Money(qr, "amount"), qr.Text("content").StartsWith("upi://pay", StringComparison.Ordinal)));
        // The answer was lost, so the device asks again. It's the same one.
        Assert.Equal(qr.ToString(), (await MakeAsync(desk, sale, 500m, qr.Id())).ToString());
        var there = Assert.Single(factory.Razorpay.QrsFor(SaleId(sale)));
        Assert.Equal(500m, there.Asked.Amount);
        Assert.InRange(there.Asked.ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(18), TimeSpan.FromMinutes(20));

        // Nobody can say it's paid before it is.
        sale["payments"] = new object[] { new { method = "upi", amount = 500, qrId = qr.Id() }, new { method = "cash", amount = 400 } };
        await desk.RefusedAsync(sale, HttpStatusCode.Conflict, "upi_not_paid");
        Assert.Equal("open", (await LookAsync(desk, qr.Id())).Text("status"));
        var payment = factory.Razorpay.PayQr(there.Id);
        Assert.Equal("paid", (await LookAsync(desk, qr.Id())).Text("status"));

        var sold = await desk.SellAsync(sale);
        Assert.Equal(["upi 500.00", "cash 400.00"], sold.GetProperty("payments").EnumerateArray().Select(p => $"{p.Text("method")} {p.Text("amount")}"));
        Assert.Equal(sold.ToString(), (await desk.SellAsync(sale)).ToString());
        Assert.Equal($"paid paid 900.00 0.00 razorpay {payment.Id} 1.18 f pos_qr 500.00 upi 1", await IntegrationDatabase.ScalarAsync<string>("""
            select concat_ws(' ', o.payment_status, i.status, i.amount_paid, i.balance_due, p.gateway_provider, p.gateway_transaction_id, p.gateway_fee,
                             p.gateway_live, l.kind, l.amount_paid, case p.payment_method when 'digital_wallet' then 'upi' end,
                             (select count(*) from public.payments n where n.sales_order_id = o.id and n.gateway_provider is not null))
            from public.sales_orders o
            join public.invoices i on i.sales_order_id = o.id
            join public.payments p on p.sales_order_id = o.id and p.gateway_provider is not null
            join public.payment_links l on l.sales_order_id = o.id
            where o.id = @id
            """, ("id", sold.Id())));

        // It counts as UPI in the shop's day.
        var day = (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).GetProperty("day").Id();
        var sales = (await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{day}")).GetProperty("day").GetProperty("sales");
        Assert.Equal((900m, 400m, 500m), (Money(sales, "taken"), Money(sales, "cash"), Money(sales, "upi")));

        // On a bill, it's only given back as a return.
        var used = await desk.Device.PostExpectingAsync($"{Qrs}/{qr.Id()}/refund", new { }, HttpStatusCode.Conflict);
        Assert.Equal("qr_used", used.Text("code"));
        // And it can't pay a second bill.
        var second = desk.Sale(sold.Text("nextBillNumber"), 500m, [new { name = "Box", unitPrice = 500, quantity = 1 }],
            ("payments", new[] { new { method = "upi", amount = 500, qrId = qr.Id() } }));
        await desk.RefusedAsync(second, HttpStatusCode.Conflict, "upi_not_paid");
        Assert.Empty(factory.Razorpay.RefundsOf(payment.Id));
    }

    [IntegrationFact]
    public async Task ASaleCanOnlyUseItsOwnMoney()
    {
        var (desk, _) = await ShopAsync("qr-wrong");
        var (other, _) = await ShopAsync("qr-other");
        var sale = desk.Sale(desk.NextBill, 300m, [new { name = "Box", unitPrice = 300, quantity = 1 }]);
        var theirs = await PaidAsync(other, other.Sale(other.NextBill, 300m, []), 300m);
        var less = await PaidAsync(desk, sale, 299m);

        object Upi(Guid id, string method = "upi") => new[] { new { method, amount = 300, qrId = id } };
        foreach (var id in new[] { theirs.Qr, less.Qr, Guid.NewGuid() })
        {
            sale["payments"] = Upi(id);
            await desk.RefusedAsync(sale, HttpStatusCode.Conflict, "upi_not_paid");
        }

        sale["payments"] = Upi(less.Qr, "card");
        await desk.SellAsync(sale, HttpStatusCode.BadRequest);
        sale["payments"] = new[] { new { method = "upi", amount = 150, qrId = less.Qr }, new { method = "upi", amount = 150, qrId = less.Qr } };
        await desk.SellAsync(sale, HttpStatusCode.BadRequest);

        // Nor can another brand's device see or stop it.
        foreach (var what in new[] { "close", "refund" })
        {
            await desk.Device.PostExpectingAsync($"{Qrs}/{theirs.Qr}/{what}", new { }, HttpStatusCode.NotFound);
        }

        Assert.Equal("paid", (await LookAsync(other, theirs.Qr)).Text("status"));
        // A QR's id is for one sale and one amount.
        var again = await desk.Device.PostExpectingAsync(Qrs, new { id = less.Qr, saleId = sale["id"], amount = 300 }, HttpStatusCode.Conflict);
        Assert.Equal("qr_id", again.Text("code"));
        foreach (var amount in new object[] { 0.99, 0, -5, 10.001 })
        {
            await desk.Device.PostExpectingAsync(Qrs, new { id = Guid.NewGuid(), saleId = sale["id"], amount }, HttpStatusCode.BadRequest);
        }
    }

    [IntegrationFact]
    public async Task MoneyForAQrNobodyUsedGoesBack()
    {
        var (desk, key) = await ShopAsync("qr-back");

        // Staff stopped it, and the customer had it open already.
        var sale = desk.Sale(desk.NextBill, 200m, [new { name = "Box", unitPrice = 200, quantity = 1 }]);
        var late = await MakeAsync(desk, sale, 200m);
        Assert.Equal("closed", (await CloseAsync(desk, late.Id())).Text("status"));
        var lateQr = Assert.Single(factory.Razorpay.QrsFor(SaleId(sale)));
        Assert.Equal("closed", lateQr.Status);
        var latePayment = factory.Razorpay.PayQr(lateQr.Id);

        // They paid while staff were stopping it, so it's paid.
        var just = await MakeAsync(desk, sale, 200m);
        var justPayment = factory.Razorpay.PayQr(factory.Razorpay.QrsFor(SaleId(sale)).Single(q => q.Status == "active").Id);
        Assert.Equal("paid", (await CloseAsync(desk, just.Id())).Text("status"));

        // The late one goes back by itself, however often it's asked about.
        await Task.WhenAll(CheckAsync(desk, 5), CheckAsync(desk, 5));
        await CheckAsync(desk, 5);
        Assert.Equal(200m, Assert.Single(factory.Razorpay.RefundsOf(latePayment.Id)).Amount);
        Assert.Equal(("closed", "refunded"), (await StateAsync(late.Id())));
        Assert.Empty(factory.Razorpay.RefundsOf(justPayment.Id));

        // They pay in cash after all. Nobody took the paid one off the bill, so it goes back once the sale is saved.
        await desk.SellAsync(sale);
        await CheckAsync(desk, 5);
        Assert.Single(factory.Razorpay.RefundsOf(justPayment.Id));

        // Staff take a paid one off. First Razorpay is out of money, then it isn't.
        var next = desk.Sale((await desk.Device.GetExpectingOkAsync($"{Pos}/start")).Text("nextBillNumber"), 80m, [new { name = "Soap", unitPrice = 80, quantity = 1 }]);
        var (qr, payment) = await PaidAsync(desk, next, 80m);
        factory.Razorpay.NextRefunds(key, RefundAnswer.Refuse, RefundAnswer.AnswerLost);
        var no = await desk.Device.PostExpectingAsync($"{Qrs}/{qr}/refund", new { }, HttpStatusCode.Conflict);
        Assert.Equal("refund_refused", no.Text("code"));
        Assert.Equal("paid", (await LookAsync(desk, qr)).Text("status"));
        var back = await desk.Device.PostExpectingAsync($"{Qrs}/{qr}/refund", new { }, HttpStatusCode.OK);
        Assert.Equal(("closed", "waiting"), (back.Text("status"), back.Text("refundStatus")));
        await desk.Device.PostExpectingAsync($"{Qrs}/{qr}/refund", new { }, HttpStatusCode.OK);
        await CheckAsync(desk, 5);
        Assert.Single(factory.Razorpay.RefundsOf(payment));
        Assert.Equal(("closed", "refunded"), await StateAsync(qr));
        next["payments"] = new[] { new { method = "upi", amount = 80, qrId = qr } };
        await desk.RefusedAsync(next, HttpStatusCode.Conflict, "upi_not_paid");
    }

    [IntegrationFact]
    public async Task ItClosesByItselfAndRazorpayCanBeAway()
    {
        var (desk, key) = await ShopAsync("qr-away");
        var sale = desk.Sale(desk.NextBill, 200m, [new { name = "Box", unitPrice = 200, quantity = 1 }]);

        // Nobody paid in time.
        var old = await MakeAsync(desk, sale, 200m);
        var oldQr = Assert.Single(factory.Razorpay.QrsFor(SaleId(sale))).Id;
        await CheckAsync(desk, 21);
        Assert.Equal("open", (await StateAsync(old.Id())).Status);
        await CheckAsync(desk, 15);
        Assert.Equal("closed", (await StateAsync(old.Id())).Status);

        // Razorpay doesn't answer. Nothing is decided on a guess.
        var qr = await MakeAsync(desk, sale, 200m);
        var payment = factory.Razorpay.PayQr(factory.Razorpay.QrsFor(SaleId(sale)).Single(q => q.Id != oldQr).Id);
        factory.Razorpay.GoAway(key);
        Assert.Equal("open", (await LookAsync(desk, qr.Id())).Text("status"));
        await CloseAsync(desk, qr.Id(), HttpStatusCode.ServiceUnavailable);
        sale["payments"] = new[] { new { method = "upi", amount = 200, qrId = qr.Id() } };
        await desk.RefusedAsync(sale, HttpStatusCode.ServiceUnavailable, "razorpay_no_answer");
        var made = await desk.Device.PostExpectingAsync(Qrs, new { id = Guid.NewGuid(), saleId = sale["id"], amount = 200 }, HttpStatusCode.ServiceUnavailable);
        Assert.Equal("razorpay_no_answer", made.Text("code"));
        factory.Razorpay.ComeBack(key);

        // The device never asked again. The check finds the money, and keeps it for the sale that's still on the device.
        await CheckAsync(desk, 5);
        Assert.Equal(("paid", ""), await StateAsync(qr.Id()));
        await CheckAsync(desk, 60 * 24 * 3);
        await desk.SellAsync(sale);
        Assert.Empty(factory.Razorpay.RefundsOf(payment.Id));

        factory.Razorpay.SwitchQrsOff(key);
        var no = await desk.Device.PostExpectingAsync(Qrs, new { id = Guid.NewGuid(), saleId = Guid.NewGuid(), amount = 200 }, HttpStatusCode.Conflict);
        Assert.Equal("qr_refused", no.Text("code"));
        Assert.StartsWith("Razorpay hasn't switched on QR codes", no.Text("detail"), StringComparison.Ordinal);
    }

    [IntegrationFact]
    public async Task RazorpayTellsUsToo()
    {
        var (desk, _) = await ShopAsync("qr-hook");
        var secret = (await desk.Brand.Client.GetExpectingOkAsync("/api/v1/integrations/razorpay"));
        Assert.Contains("qr_code.credited", secret.GetProperty("webhookEvents").EnumerateArray().Select(e => e.GetString()));
        var sale = desk.Sale(desk.NextBill, 200m, [new { name = "Box", unitPrice = 200, quantity = 1 }]);
        var qr = await MakeAsync(desk, sale, 200m);
        var there = Assert.Single(factory.Razorpay.QrsFor(SaleId(sale)));
        var payment = factory.Razorpay.PayQr(there.Id);

        await WebhookAsync(desk, secret.Text("webhookSecret"), "qr_someone_elses", payment);
        Assert.Equal("open", (await StateAsync(qr.Id())).Status);
        await WebhookAsync(desk, secret.Text("webhookSecret"), there.Id, payment with { Status = "authorized" });
        Assert.Equal("open", (await StateAsync(qr.Id())).Status);
        await Task.WhenAll(WebhookAsync(desk, secret.Text("webhookSecret"), there.Id, payment), WebhookAsync(desk, secret.Text("webhookSecret"), there.Id, payment));
        Assert.Equal(("paid", ""), await StateAsync(qr.Id()));

        // One that was stopped first goes back.
        var late = await MakeAsync(desk, sale, 200m);
        await CloseAsync(desk, late.Id());
        var lateQr = factory.Razorpay.QrsFor(SaleId(sale)).Single(q => q.Id != there.Id);
        var latePayment = factory.Razorpay.PayQr(lateQr.Id);
        await WebhookAsync(desk, secret.Text("webhookSecret"), lateQr.Id, latePayment);
        Assert.Equal(("closed", "waiting"), await StateAsync(late.Id()));
        await CheckAsync(desk, 0);
        Assert.Single(factory.Razorpay.RefundsOf(latePayment.Id));
    }

    [IntegrationFact]
    public async Task WithoutInternetTheSaleIsKeptAndItsMoneyFound()
    {
        var (desk, key) = await ShopAsync("qr-offline");

        // The internet dropped while the customer paid, so staff said they had. Razorpay knows it too by the time it's sent.
        var sale = Offline(desk, desk.NextBill, 250m);
        var (qr, payment) = await PaidAsync(desk, sale, 250m, look: false);
        sale["payments"] = new[] { new { method = "upi", amount = 250, qrId = qr } };
        // Razorpay is away when it's sent, so the device keeps it and sends it again.
        factory.Razorpay.GoAway(key);
        await desk.RefusedAsync(sale, HttpStatusCode.ServiceUnavailable, "razorpay_no_answer");
        factory.Razorpay.ComeBack(key);
        var sold = await desk.SellAsync(sale);
        Assert.Empty(await NotesAsync(desk, sold.Id()));
        Assert.Equal(payment, await PaymentOfAsync(sold.Id()));

        // It had closed by then, and the money came at the last moment. It's still for this sale.
        var slow = Offline(desk, sold.Text("nextBillNumber"), 100m);
        var slowQr = await MakeAsync(desk, slow, 100m);
        await CloseAsync(desk, slowQr.Id());
        var slowPayment = factory.Razorpay.PayQr(Assert.Single(factory.Razorpay.QrsFor(SaleId(slow))).Id);
        slow["payments"] = new[] { new { method = "upi", amount = 100, qrId = slowQr.Id() } };
        sold = await desk.SellAsync(slow);
        Assert.Equal(slowPayment.Id, await PaymentOfAsync(sold.Id()));

        // Razorpay never heard of this one. The sale is kept, and the owner is told to look.
        var lost = Offline(desk, sold.Text("nextBillNumber"), 70m);
        var lostQr = await MakeAsync(desk, lost, 70m);
        lost["payments"] = new[] { new { method = "upi", amount = 70, qrId = lostQr.Id() } };
        sold = await desk.SellAsync(lost);
        var note = Assert.Single(await NotesAsync(desk, sold.Id()));
        Assert.Equal(("upi", 70m), (note.Text("kind"), Money(note, "amount")));
        Assert.Equal("", await PaymentOfAsync(sold.Id()));

        // And if it comes after that, the brand keeps it: the customer left with what they paid for.
        var lastPayment = factory.Razorpay.PayQr(Assert.Single(factory.Razorpay.QrsFor(SaleId(lost))).Id);
        await CheckAsync(desk, 5);
        Assert.Empty(factory.Razorpay.RefundsOf(lastPayment.Id).Concat(factory.Razorpay.RefundsOf(slowPayment.Id)).Concat(factory.Razorpay.RefundsOf(payment)));
    }

    [IntegrationFact]
    public async Task WhatComesBackGoesToWhereItWasPaidFrom()
    {
        var (desk, key) = await ShopAsync("qr-return");
        var sale = desk.Sale(desk.NextBill, 900m, [new { name = "Jar", unitPrice = 300, quantity = 3 }]);
        var (qr, payment) = await PaidAsync(desk, sale, 600m);
        sale["payments"] = new object[] { new { method = "upi", amount = 600, qrId = qr }, new { method = "cash", amount = 300 } };
        var sold = await desk.SellAsync(sale);
        var unlocked = await desk.Device.PostExpectingAsync($"{Pos}/unlock", new { staffId = desk.ManagerId, pin = PosDesk.ManagerPin }, HttpStatusCode.OK);
        desk = desk with { UnlockId = unlocked.GetProperty("unlockId").GetGuid() };
        await desk.Device.PostExpectingAsync($"{Pos}/days", new { id = Guid.NewGuid(), unlockId = desk.UnlockId, openingCash = 500 }, HttpStatusCode.OK);

        var bill = await BillAsync(desk, sold.Id());
        Assert.Equal(600m, Money(bill, "byRazorpay"));
        // All of it is more than Razorpay has.
        var refused = await desk.Device.PostExpectingAsync($"{Pos}/returns", Return(desk, bill, 3, 900m), HttpStatusCode.Conflict);
        Assert.Equal("razorpay_cant", refused.Text("code"));

        factory.Razorpay.NextRefunds(key, RefundAnswer.OnItsWay, RefundAnswer.Refuse);
        var back = Return(desk, bill, 1, 300m);
        var made = await desk.Device.PostExpectingAsync($"{Pos}/returns", back, HttpStatusCode.OK);
        Assert.Equal(("razorpay", 300m, false), (made.Text("method"), Money(made, "amount"), made.GetProperty("failed").GetBoolean()));
        Assert.Equal(made.ToString(), (await desk.Device.PostExpectingAsync($"{Pos}/returns", back, HttpStatusCode.OK)).ToString());
        Assert.Equal(300m, Assert.Single(factory.Razorpay.RefundsOf(payment)).Amount);

        // In the day it's UPI, and not out of the drawer.
        var day = (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).GetProperty("day");
        Assert.Equal(("upi", 300m), (day.GetProperty("returns")[0].Text("method"), Money(day.GetProperty("returns")[0], "amount")));
        var given = (await desk.Brand.Client.GetExpectingOkAsync($"{Days}/{day.Id()}")).GetProperty("day").GetProperty("givenBack");
        Assert.Equal((300m, 0m, 300m), (Money(given, "total"), Money(given, "cash"), Money(given, "upi")));

        // Razorpay says no to the next one. It's saved, and says so.
        bill = await BillAsync(desk, sold.Id());
        Assert.Equal(300m, Money(bill, "byRazorpay"));
        made = await desk.Device.PostExpectingAsync($"{Pos}/returns", Return(desk, bill, 1, 300m), HttpStatusCode.OK);
        Assert.True(made.GetProperty("failed").GetBoolean());
        var refunds = (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{sold.Id()}/payments")).GetProperty("refunds").EnumerateArray();
        Assert.Contains(refunds, r => r.ToString().Contains("failed", StringComparison.Ordinal));
        // The brand still has that money, so nothing else is given back here until it's sorted out in Orders.
        Assert.Equal("orders", (await BillAsync(desk, sold.Id())).Text("locked"));
    }

    [IntegrationFact]
    public async Task TheOwnerPicksIt()
    {
        var desk = await factory.DeskAsync("qr-pick");
        object Rules(string? upiBy) => new { sellerDiscountPercent = 10, lockAfterMinutes = 5, upiBy };
        async Task<string> StartAsync() => (await desk.Device.GetExpectingOkAsync($"{Pos}/start")).Text("upiBy");

        var page = await desk.Brand.Client.GetExpectingOkAsync(Settings);
        Assert.Equal(("own", JsonValueKind.Null), (page.Text("upiBy"), page.GetProperty("razorpay").ValueKind));
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, Rules("razorpay"), HttpStatusCode.BadRequest);
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, Rules("paytm"), HttpStatusCode.BadRequest);
        var off = await desk.Device.PostExpectingAsync(Qrs, new { id = Guid.NewGuid(), saleId = Guid.NewGuid(), amount = 200 }, HttpStatusCode.Conflict);
        Assert.Equal("razorpay_off", off.Text("code"));

        await ConnectAsync(desk.Brand);
        Assert.Equal("own", await StartAsync());
        page = await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, Rules("razorpay"), HttpStatusCode.OK);
        Assert.Equal(("razorpay", "test"), (page.Text("upiBy"), page.Text("razorpay")));
        Assert.Equal("razorpay", await StartAsync());
        // A page from before this changes something else.
        page = await desk.Brand.Client.SendExpectingAsync(HttpMethod.Put, Settings, Rules(null), HttpStatusCode.OK);
        Assert.Equal("razorpay", page.Text("upiBy"));

        // Without Razorpay, the brand's own QR is back.
        await desk.Brand.Client.SendExpectingAsync(HttpMethod.Delete, "/api/v1/integrations/razorpay", null, HttpStatusCode.NoContent);
        Assert.Equal("own", await StartAsync());
        Assert.Equal("own", (await desk.Brand.Client.GetExpectingOkAsync(Settings)).Text("upiBy"));
    }

    /// <summary>A counter whose brand uses Razorpay QRs, and its key.</summary>
    private async Task<(PosDesk Desk, string KeyId)> ShopAsync(string label)
    {
        var desk = await factory.DeskAsync(label);
        var key = await ConnectAsync(desk.Brand);
        await desk.Brand.Client.SendExpectingAsync(
            HttpMethod.Put, Settings, new { sellerDiscountPercent = 10, lockAfterMinutes = 5, upiBy = "razorpay" }, HttpStatusCode.OK);
        return (desk, key);
    }

    private static async Task<string> ConnectAsync(TestFarm brand)
    {
        var keyId = NewKeyId();
        await brand.Client.SendExpectingAsync(HttpMethod.Put, "/api/v1/integrations/razorpay", new { keyId, keySecret = ValidSecret }, HttpStatusCode.OK);
        return keyId;
    }

    private static Guid SaleId(Dictionary<string, object?> sale) => (Guid)sale["id"]!;

    private static Task<JsonElement> MakeAsync(PosDesk desk, Dictionary<string, object?> sale, decimal amount, Guid? id = null) =>
        desk.Device.PostExpectingAsync(Qrs, new { id = id ?? Guid.NewGuid(), saleId = sale["id"], amount }, HttpStatusCode.OK);

    private async Task<(Guid Qr, string Payment)> PaidAsync(PosDesk desk, Dictionary<string, object?> sale, decimal amount, bool look = true)
    {
        var qr = await MakeAsync(desk, sale, amount);
        var payment = factory.Razorpay.PayQr(factory.Razorpay.QrsFor(SaleId(sale)).Single(q => q.Status == "active").Id);
        if (look)
        {
            Assert.Equal("paid", (await LookAsync(desk, qr.Id())).Text("status"));
        }

        return (qr.Id(), payment.Id);
    }

    private static Task<JsonElement> LookAsync(PosDesk desk, Guid id) => desk.Device.GetExpectingOkAsync($"{Qrs}/{id}");

    private static Task<JsonElement> CloseAsync(PosDesk desk, Guid id, HttpStatusCode expected = HttpStatusCode.OK) =>
        desk.Device.PostExpectingAsync($"{Qrs}/{id}/close", new { }, expected);

    private static async Task<(string Status, string Refund)> StateAsync(Guid id) => (
        await IntegrationDatabase.ScalarAsync<string>("select status from public.pos_upi_qrs where id = @id", ("id", id)),
        await IntegrationDatabase.ScalarAsync<string>("select coalesce(refund_status, '') from public.pos_upi_qrs where id = @id", ("id", id)));

    /// <summary>The check that runs by itself, as if it's <paramref name="minutesLater"/> for this brand's QRs.</summary>
    private async Task CheckAsync(PosDesk desk, int minutesLater)
    {
        await IntegrationDatabase.ExecuteAsync("""
            update public.pos_upi_qrs
            set created_at = created_at - make_interval(mins => @minutes), expires_at = expires_at - make_interval(mins => @minutes),
                check_at = check_at - make_interval(mins => @minutes)
            where organization_id = @id
            """, ("minutes", minutesLater), ("id", desk.Brand.OrganizationId));
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PosUpiQrs>().CheckDueAsync(CancellationToken.None);
    }

    private async Task WebhookAsync(PosDesk desk, string secret, string qrId, RazorpayPayment payment)
    {
        var connection = await IntegrationDatabase.ScalarAsync<Guid>(
            "select id from public.integration_connections where organization_id = @id and provider = 'razorpay'", desk.Brand.OrganizationId);
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            entity = "event",
            @event = "qr_code.credited",
            contains = new[] { "payment", "qr_code" },
            payload = new
            {
                payment = new
                {
                    entity = new
                    {
                        id = payment.Id, entity = "payment", amount = (long)(payment.Amount * 100), currency = "INR", status = payment.Status,
                        order_id = (string?)null, method = "upi", fee = 118,
                    },
                },
                qr_code = new
                {
                    entity = new { id = qrId, entity = "qr_code", type = "upi_qr", status = "active", payments_amount_received = 0, notes = Array.Empty<string>() },
                },
            },
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/integrations/razorpay/webhooks/{connection}") { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Add("X-Razorpay-Event-Id", $"evt_{Guid.NewGuid():N}");
        request.Headers.Add("X-Razorpay-Signature", Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body)).ToLowerInvariant());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Dictionary<string, object?> Offline(PosDesk desk, string number, decimal total) => desk.Sale(
        number, total, [new { name = "Box", unitPrice = total, quantity = 1 }],
        ("offline", new { staffId = desk.SellerId, soldAt = DateTimeOffset.UtcNow.AddMinutes(-10) }));

    private static async Task<List<JsonElement>> NotesAsync(PosDesk desk, Guid saleId) =>
        [.. (await desk.Brand.Client.GetExpectingOkAsync($"/api/v1/orders/{saleId}")).GetProperty("pos").GetProperty("offline").GetProperty("notes").EnumerateArray()];

    private static Task<string> PaymentOfAsync(Guid saleId) =>
        IntegrationDatabase.ScalarAsync<string>("select coalesce(gateway_transaction_id, '') from public.payments where sales_order_id = @id", ("id", saleId));

    private static Task<JsonElement> BillAsync(PosDesk desk, Guid saleId) =>
        desk.Device.GetExpectingOkAsync($"{Pos}/returns/bills/{saleId}?unlockId={desk.UnlockId}");

    private static object Return(PosDesk desk, JsonElement bill, int quantity, decimal amount) => new
    {
        id = Guid.NewGuid(),
        saleId = bill.GetProperty("saleId").GetGuid(),
        unlockId = desk.UnlockId,
        version = bill.Text("version"),
        lines = new[] { new { lineId = bill.GetProperty("lines")[0].Id(), quantity } },
        reason = "changed_mind",
        method = "razorpay",
        expectedAmount = amount,
    };

    private static decimal Money(JsonElement element, string property) => element.GetProperty(property).GetDecimal();
}
