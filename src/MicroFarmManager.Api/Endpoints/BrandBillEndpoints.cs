using System.Text.Json;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Our bills as the brand sees them: what each one is made of, where to send the money, and telling us it was paid.</summary>
public static class BrandBillEndpoints
{
    internal const int MinReference = 4;
    internal const int MaxReference = 40;

    public static IEndpointRouteBuilder MapBrandBillEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/brand-plan/bills").RequireAuthorization().RequireActiveMember();
        group.MapGet("/{billId:guid}", GetAsync).WithName("GetBrandBill").RequirePermission("billing:view", "billing:manage")
            .Produces<BrandBillResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/{billId:guid}/payments", TellAsync).WithName("TellBrandBillPaid").RequirePermission("billing:manage")
            .Produces<BrandBillResponse>().ProducesValidationProblem().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapDelete("/{billId:guid}/payments", TakeBackAsync).WithName("TakeBackBrandBillPaid").RequirePermission("billing:manage")
            .Produces<BrandBillResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        return app;
    }

    private static Task<IResult> GetAsync(
        Guid billId, [FromServices] ITenantContext tenant, [FromServices] ICallerContext caller, [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, (conn, tx) =>
            BillAsync(conn, tx, tenant.FarmId.Value, billId, isTeam: false, cancellationToken), cancellationToken);

    /// <summary>The brand says it paid. It waits until our team has seen the money, and saying it twice is saying it once.</summary>
    private static Task<IResult> TellAsync(
        Guid billId, TellPaidRequest request, [FromServices] ITenantContext tenant, [FromServices] ICallerContext caller,
        [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (conn, tx) =>
        {
            await PlatformFees.LockAsync(conn, tx, orgId, cancellationToken);
            if (await PlatformBills.FindAsync(conn, tx, orgId, billId, cancellationToken) is not { } bill)
            {
                return NoBill();
            }

            if (bill.Left > 0m && !bill.IsChecking)
            {
                var payment = new NewBillPayment(request.Amount, request.TaxKeptBack, request.Method, request.Reference, null);
                if (payment.Check(bill.Left, needsReference: true) is { } errors)
                {
                    return Results.ValidationProblem(errors);
                }

                await using var save = EndpointHelpers.Sql(conn, tx, $"""
                    insert into public.platform_bill_payments (bill_id, organization_id, amount, tax_kept_back, method, reference, paid_on, status, told_by, is_from_brand)
                    values (@id, @org_id, @amount, @kept, @method, @reference, private.brand_today(@org_id), '{BillPaymentStates.Checking}', @user_id, true)
                    """);
                payment.AddTo(save, orgId, billId, caller.UserId);
                await save.ExecuteNonQueryAsync(cancellationToken);
            }

            return await BillAsync(conn, tx, orgId, billId, isTeam: false, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>It was said by mistake. Once our team has looked, only they can change it.</summary>
    private static Task<IResult> TakeBackAsync(
        Guid billId, [FromServices] ITenantContext tenant, [FromServices] ICallerContext caller, [FromServices] NpgsqlDataSource dataSource,
        CancellationToken cancellationToken)
    {
        var orgId = tenant.FarmId.Value;
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, caller.UserId, async (conn, tx) =>
        {
            await PlatformFees.LockAsync(conn, tx, orgId, cancellationToken);
            await using (var cancel = EndpointHelpers.Sql(conn, tx, $"""
                update public.platform_bill_payments set status = '{BillPaymentStates.Cancelled}', decided_at = now(), decided_by = @user_id
                where bill_id = @id and organization_id = @org_id and status = '{BillPaymentStates.Checking}'
                """))
            {
                cancel.Parameters
                    .AddTyped("id", NpgsqlDbType.Uuid, billId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId).AddTyped("user_id", NpgsqlDbType.Uuid, caller.UserId);
                await cancel.ExecuteNonQueryAsync(cancellationToken);
            }

            return await BillAsync(conn, tx, orgId, billId, isTeam: false, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>A whole bill, for the brand it's for and for our own team.</summary>
    /// <param name="isTeam">Says who wrote down each payment, which is nobody else's business.</param>
    internal static async Task<IResult> BillAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid orgId, Guid billId, bool isTeam, CancellationToken cancellationToken)
    {
        if (await PlatformBills.FindAsync(conn, tx, orgId, billId, cancellationToken) is not { } bill)
        {
            return NoBill();
        }

        var month = (await PlatformFees.MonthsAsync(conn, tx, orgId, cancellationToken)).Find(m => m.Month == bill.Month);
        BillParty seller, buyer;
        decimal subtotal;
        BillGst gst;
        DateOnly today;
        var lines = new List<BrandBillLine>();
        var payments = new List<BrandBillPayment>();
        await using (var load = EndpointHelpers.Sql(conn, tx, $"""
            select b.seller, b.buyer, b.subtotal, b.gst_rate_percent, b.cgst_amount, b.sgst_amount, b.igst_amount, private.brand_today(b.organization_id)
            from public.platform_bills b where b.id = @id and b.organization_id = @org_id;

            select l.kind, l.label, l.amount from public.platform_bill_lines l where l.bill_id = @id and l.organization_id = @org_id order by l.position;

            select p.id, p.amount, p.tax_kept_back, p.method, p.reference, p.paid_on, p.status, p.is_from_brand, p.told_at,
                   coalesce(nullif(btrim(told.email), ''), nullif(btrim(told.phone), '')),
                   coalesce(nullif(btrim(decided.email), ''), nullif(btrim(decided.phone), ''))
            from public.platform_bill_payments p
            left join auth.users told on told.id = p.told_by
            left join auth.users decided on decided.id = p.decided_by
            where p.bill_id = @id and p.organization_id = @org_id and p.status <> '{BillPaymentStates.Cancelled}'
            order by p.told_at desc, p.id
            """))
        {
            load.Parameters.AddTyped("id", NpgsqlDbType.Uuid, billId).AddTyped("org_id", NpgsqlDbType.Uuid, orgId);
            await using var reader = await load.ExecuteReaderAsync(cancellationToken);
            string? Text(int at) => reader.IsDBNull(at) ? null : reader.GetString(at);
            await reader.ReadAsync(cancellationToken);
            (seller, buyer) = (Party(reader.GetString(0)), Party(reader.GetString(1)));
            subtotal = reader.GetDecimal(2);
            gst = new(reader.IsDBNull(3) ? null : reader.GetDecimal(3), reader.GetDecimal(4), reader.GetDecimal(5), reader.GetDecimal(6));
            today = reader.GetFieldValue<DateOnly>(7);
            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                lines.Add(new(reader.GetString(0), reader.GetString(1), reader.GetDecimal(2)));
            }

            await reader.NextResultAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                payments.Add(new(
                    reader.GetGuid(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetString(3), Text(4), reader.GetFieldValue<DateOnly>(5),
                    reader.GetString(6), reader.GetBoolean(7), reader.GetFieldValue<DateTimeOffset>(8), isTeam ? Text(9) : null, isTeam ? Text(10) : null));
            }
        }

        // Where to pay is always today's, so nobody sends money to an account we closed.
        var ours = bill.Left > 0m ? await PlatformBills.DetailsAsync(conn, tx, cancellationToken) : null;
        return Results.Ok(new BrandBillResponse(
            RowOf(bill, today), seller, buyer, lines,
            month is not null && lines.Any(l => l.Kind == BillLineKinds.Fee) ? BrandPlanEndpoints.PastOf(month) : null,
            subtotal, gst.RatePercent, gst.Cgst, gst.Sgst, gst.Igst,
            Gstin.IsUnionTerritory(Gstin.StateCode(seller.GstNumber)) ? "UTGST" : "SGST",
            payments,
            ours is null ? null : new(ours.Us.Name, ours.UpiId, ours.BankAccountName, ours.BankAccountNumber, ours.BankIfsc, ours.BankName)));
    }

    internal static BrandBillRow RowOf(PlatformBill bill, DateOnly today) => new(
        bill.Id, bill.Number, BrandPlanEndpoints.Written(bill.Month), bill.BilledOn, bill.DueOn, bill.Total, bill.Left, bill.StepOn(today),
        bill.Left > 0m ? Math.Max(today.DayNumber - bill.DueOn.DayNumber, 0) : 0, bill.NotFound && bill.Left > 0m,
        bill.Left > 0m ? bill.PauseFrom : null);

    internal static IResult NoBill() => EndpointHelpers.NotFound("There's no bill like that.");

    private static BillParty Party(string json) => JsonSerializer.Deserialize<BillParty>(json, BillEndpoints.Json)!;
}

/// <summary>A payment as somebody typed it.</summary>
internal sealed record NewBillPayment(decimal? Amount, decimal? TaxKeptBack, string? Method, string? Reference, DateOnly? PaidOn)
{
    public static readonly string[] Methods = ["upi", "bank", "cash", "other"];

    /// <summary>What's wrong with it, or null.</summary>
    /// <param name="left">What's still to pay.</param>
    public Dictionary<string, string[]>? Check(decimal left, bool needsReference)
    {
        var errors = new Dictionary<string, string[]>();
        var kept = TaxKeptBack ?? 0m;
        if (Amount is null or < 0m || Amount != Math.Round(Amount.Value, 2) || Amount + kept <= 0m)
        {
            errors[nameof(Amount)] = ["Type an amount in rupees."];
        }
        else if (kept < 0m || kept != Math.Round(kept, 2))
        {
            errors[nameof(TaxKeptBack)] = ["Type an amount in rupees."];
        }
        else if (Amount + kept > left)
        {
            errors[nameof(Amount)] = [$"{EndpointHelpers.PriceText(left, "INR")} is left to pay."];
        }

        if (!Methods.Contains(Method))
        {
            errors[nameof(Method)] = ["Choose how it was paid."];
        }

        var reference = EndpointHelpers.TrimOrNull(Reference);
        if (needsReference && reference is null)
        {
            errors[nameof(Reference)] = ["Type the payment's reference number."];
        }
        else if (reference is not null && (reference.Length is < BrandBillEndpoints.MinReference or > BrandBillEndpoints.MaxReference))
        {
            errors[nameof(Reference)] = ["Check this number. Your payment app or bank shows it with the payment."];
        }

        return errors.Count > 0 ? errors : null;
    }

    public void AddTo(NpgsqlCommand command, Guid organizationId, Guid billId, Guid? userId) => command.Parameters
        .AddTyped("id", NpgsqlDbType.Uuid, billId)
        .AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
        .AddTyped("amount", NpgsqlDbType.Numeric, Amount)
        .AddTyped("kept", NpgsqlDbType.Numeric, TaxKeptBack ?? 0m)
        .AddTyped("method", NpgsqlDbType.Text, Method)
        .AddTyped("reference", NpgsqlDbType.Text, EndpointHelpers.TrimOrNull(Reference))
        .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
}

public sealed record TellPaidRequest
{
    public decimal? Amount { get; init; }

    /// <summary>Tax the brand kept back and pays to the government for us (TDS).</summary>
    public decimal? TaxKeptBack { get; init; }

    /// <summary>upi, bank, cash or other.</summary>
    public string? Method { get; init; }

    /// <summary>The payment's own number, so our team can find it.</summary>
    public string? Reference { get; init; }
}

/// <param name="Month">Such as <c>2027-04</c>.</param>
/// <param name="Left">What's still to pay.</param>
/// <param name="Step">to_pay, late, checking or paid.</param>
/// <param name="DaysLate">0 until the day after it's due.</param>
/// <param name="NotFound">Our team couldn't find the last payment the brand told us about.</param>
/// <param name="PauseFrom">From when the brand's online orders may be paused for it. Null until its owner is told, and once it's paid.</param>
public sealed record BrandBillRow(
    Guid Id, string Number, string Month, DateOnly BilledOn, DateOnly DueOn, decimal Total, decimal Left, string Step, int DaysLate, bool NotFound,
    DateOnly? PauseFrom);

/// <param name="Sales">How our part of the month's sales was worked out. Null when the bill only has extra lines.</param>
/// <param name="GstRatePercent">Null when we charge no GST.</param>
/// <param name="StateTaxName">SGST, or UTGST when we're in a union territory.</param>
/// <param name="Payments">Newest first, without the ones that were taken back.</param>
/// <param name="PayTo">Where to send the money today. Null once it's paid.</param>
public sealed record BrandBillResponse(
    BrandBillRow Bill,
    BillParty Seller,
    BillParty Buyer,
    IReadOnlyList<BrandBillLine> Lines,
    BrandPlanMonth? Sales,
    decimal Subtotal,
    decimal? GstRatePercent,
    decimal Cgst,
    decimal Sgst,
    decimal Igst,
    string StateTaxName,
    IReadOnlyList<BrandBillPayment> Payments,
    BrandBillPayTo? PayTo);

/// <param name="Kind">fee, setup, extra or off.</param>
/// <param name="Amount">Before GST, and below zero for something off.</param>
public sealed record BrandBillLine(string Kind, string Label, decimal Amount);

/// <param name="Status">checking, confirmed or not_found.</param>
/// <param name="IsFromBrand">The brand told us. False when our team wrote it down.</param>
/// <param name="ToldBy">Only for our own team.</param>
/// <param name="DecidedBy">Only for our own team.</param>
public sealed record BrandBillPayment(
    Guid Id, decimal Amount, decimal TaxKeptBack, string Method, string? Reference, DateOnly PaidOn, string Status, bool IsFromBrand, DateTimeOffset ToldAt,
    string? ToldBy, string? DecidedBy);

public sealed record BrandBillPayTo(
    string Name, string? UpiId, string? BankAccountName, string? BankAccountNumber, string? BankIfsc, string? BankName);
