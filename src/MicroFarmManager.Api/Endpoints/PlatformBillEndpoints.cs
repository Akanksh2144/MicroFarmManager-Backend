using System.Security.Claims;
using MicroFarmManager.Api.Integrations;
using MicroFarmManager.Api.Orders;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>Our own team's side of the bills: what came in, extra lines for the next one, and brands that leave or come back.</summary>
public static class PlatformBillEndpoints
{
    private const decimal MaxAmount = 10_000_000m;
    private const int MaxLabel = 120;

    public static IEndpointRouteBuilder MapPlatformBillEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/admin/brands/{id:guid}").RequirePlatformTeam();
        group.MapGet("/bills/{billId:guid}", GetBillAsync).WithName("GetPlatformBill")
            .Produces<BrandBillResponse>().ProducesProblem(StatusCodes.Status404NotFound);
        group.MapPost("/bills/{billId:guid}/payments", MarkPaidAsync).WithName("MarkPlatformBillPaid")
            .Produces<BrandBillResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/bills/{billId:guid}/payments/{paymentId:guid}/not-found", NotFoundAsync).WithName("PlatformBillPaymentNotFound")
            .Produces<BrandBillResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/bills/{billId:guid}/payments/{paymentId:guid}/undo", UndoAsync).WithName("UndoPlatformBillPayment")
            .Produces<BrandBillResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/extras", AddExtraAsync).WithName("AddPlatformBillExtra")
            .Produces<PlatformBrandResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapDelete("/extras/{extraId:guid}", CancelExtraAsync).WithName("CancelPlatformBillExtra")
            .Produces<PlatformBrandResponse>().ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/stop", StopAsync).WithName("StopChargingPlatformBrand")
            .Produces<PlatformBrandResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        group.MapPost("/resume", ResumeAsync).WithName("ResumeChargingPlatformBrand")
            .Produces<PlatformBrandResponse>().ProducesValidationProblem()
            .ProducesProblem(StatusCodes.Status404NotFound).ProducesProblem(StatusCodes.Status409Conflict);
        return app;
    }

    private static Task<IResult> GetBillAsync(
        Guid id, Guid billId, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        EndpointHelpers.ExecuteAsCallerAsync(dataSource, OrganizationAuthorization.CallerId(user), (conn, tx) =>
            BrandBillEndpoints.BillAsync(conn, tx, id, billId, isTeam: true, cancellationToken), cancellationToken);

    /// <summary>Our team saw the money. When the brand told us about it, this is that payment, put right where it was typed wrong.</summary>
    private static async Task<IResult> MarkPaidAsync(
        Guid id, Guid billId, MarkPaidRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, [FromServices] OwnerNews news,
        CancellationToken cancellationToken)
    {
        var isPauseOver = false;
        var result = await PaymentAsync(dataSource, user, id, billId, async (conn, tx, bill, userId, today) =>
        {
            if (bill.Left == 0m)
            {
                return PlatformBrandEndpoints.Conflict("paid", "This bill is paid already.");
            }

            if (bill.IsChecking && request.PaymentId is null)
            {
                return PlatformBrandEndpoints.Conflict("checking", "The brand says it paid. Look at that payment first.");
            }

            var payment = new NewBillPayment(request.Amount, request.TaxKeptBack, request.Method, request.Reference, request.PaidOn);
            var errors = payment.Check(bill.Left, needsReference: false) ?? [];
            if (request.PaidOn is not { } day || day > today || day < today.AddYears(-1))
            {
                errors[nameof(request.PaidOn)] = ["Choose the day the money came in."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using var save = EndpointHelpers.Sql(conn, tx, request.PaymentId is null
                ? $"""
                   insert into public.platform_bill_payments (
                       bill_id, organization_id, amount, tax_kept_back, method, reference, paid_on, status, told_by, is_from_brand, decided_by, decided_at)
                   values (@id, @org_id, @amount, @kept, @method, @reference, @day, '{BillPaymentStates.Confirmed}', @user_id, false, @user_id, now())
                   """
                // One we didn't find can still turn up.
                : $"""
                   update public.platform_bill_payments
                   set amount = @amount, tax_kept_back = @kept, method = @method, reference = @reference, paid_on = @day,
                       status = '{BillPaymentStates.Confirmed}', decided_by = @user_id, decided_at = now()
                   where id = @payment_id and bill_id = @id and organization_id = @org_id
                     and status in ('{BillPaymentStates.Checking}', '{BillPaymentStates.NotFound}')
                   """);
            payment.AddTo(save, id, billId, userId);
            save.Parameters.AddTyped("day", NpgsqlDbType.Date, request.PaidOn).AddTyped("payment_id", NpgsqlDbType.Uuid, request.PaymentId);
            if (await save.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                return Changed();
            }

            isPauseOver = await BrandPauses.EndAsync(conn, tx, id, PauseEnds.Paid, userId, cancellationToken);
            return null;
        }, cancellationToken);
        if (isPauseOver)
        {
            await news.SendAsync(id, cancellationToken);
        }

        return result;
    }

    /// <summary>Our team looked and the money isn't there. The brand can tell us again.</summary>
    private static Task<IResult> NotFoundAsync(
        Guid id, Guid billId, Guid paymentId, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        PaymentAsync(dataSource, user, id, billId, async (conn, tx, _, userId, _) =>
        {
            await using var save = EndpointHelpers.Sql(conn, tx, $"""
                update public.platform_bill_payments set status = '{BillPaymentStates.NotFound}', decided_by = @user_id, decided_at = now()
                where id = @payment_id and bill_id = @id and organization_id = @org_id and status = '{BillPaymentStates.Checking}'
                """);
            AddPayment(save, id, billId, paymentId, userId);
            return await save.ExecuteNonQueryAsync(cancellationToken) == 1 ? null : Changed();
        }, cancellationToken);

    /// <summary>What the brand told us waits again, and what our team wrote down is taken away.</summary>
    private static Task<IResult> UndoAsync(
        Guid id, Guid billId, Guid paymentId, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        PaymentAsync(dataSource, user, id, billId, async (conn, tx, bill, userId, _) =>
        {
            await using var save = EndpointHelpers.Sql(conn, tx, $"""
                update public.platform_bill_payments
                set status = case when is_from_brand and not @is_checking then '{BillPaymentStates.Checking}' else '{BillPaymentStates.Cancelled}' end,
                    decided_by = case when is_from_brand and not @is_checking then null else @user_id end,
                    decided_at = case when is_from_brand and not @is_checking then null else now() end
                where id = @payment_id and bill_id = @id and organization_id = @org_id
                  and status in ('{BillPaymentStates.Confirmed}', '{BillPaymentStates.NotFound}')
                """);
            AddPayment(save, id, billId, paymentId, userId);
            save.Parameters.AddTyped("is_checking", NpgsqlDbType.Boolean, bill.IsChecking);
            return await save.ExecuteNonQueryAsync(cancellationToken) == 1 ? null : Changed();
        }, cancellationToken);

    private static Task<IResult> AddExtraAsync(
        Guid id, AddBillExtraRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        PlatformBrandEndpoints.ChangeAsync(dataSource, user, id, async (conn, tx, brand, userId) =>
        {
            if (brand.AgreedAt is null)
            {
                return PlatformBrandEndpoints.Conflict("not_agreed", "Its owner hasn't agreed to the price yet, so there's no bill to add it to.");
            }

            var errors = new Dictionary<string, string[]>();
            if (!BillLineKinds.Extras.Contains(request.Kind))
            {
                errors[nameof(request.Kind)] = ["Choose what the line is."];
            }

            var label = EndpointHelpers.TrimOrNull(request.Label);
            if (label is null || label.Length > MaxLabel)
            {
                errors[nameof(request.Label)] = [label is null ? "Say what it's for. The brand reads it on its bill." : $"Keep it to {MaxLabel} letters."];
            }

            if (request.Amount is null or <= 0m or > MaxAmount || request.Amount != Math.Round(request.Amount.Value, 2))
            {
                errors[nameof(request.Amount)] = ["Type an amount in rupees."];
            }

            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            await using var add = EndpointHelpers.Sql(conn, tx, """
                insert into public.platform_fee_extras (organization_id, kind, label, amount, added_by) values (@org_id, @kind, @label, @amount, @user_id)
                """);
            add.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, id)
                .AddTyped("kind", NpgsqlDbType.Text, request.Kind)
                .AddTyped("label", NpgsqlDbType.Text, label)
                .AddTyped("amount", NpgsqlDbType.Numeric, request.Amount)
                .AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await add.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);

    private static Task<IResult> CancelExtraAsync(
        Guid id, Guid extraId, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        PlatformBrandEndpoints.ChangeAsync(dataSource, user, id, async (conn, tx, _, userId) =>
        {
            await using var cancel = EndpointHelpers.Sql(conn, tx, """
                update public.platform_fee_extras e set cancelled_at = now(), cancelled_by = @user_id
                where e.id = @id and e.organization_id = @org_id and e.cancelled_at is null
                  and not exists (select 1 from public.platform_bill_lines l where l.extra_id = e.id)
                """);
            cancel.Parameters
                .AddTyped("id", NpgsqlDbType.Uuid, extraId).AddTyped("org_id", NpgsqlDbType.Uuid, id).AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            return await cancel.ExecuteNonQueryAsync(cancellationToken) == 1
                ? null
                : PlatformBrandEndpoints.Conflict("billed", "It's on a bill already, or somebody took it back.");
        }, cancellationToken);

    /// <summary>A brand leaves: nothing after its last day counts, and its last month has the minimum for its days.</summary>
    private static Task<IResult> StopAsync(
        Guid id, StopChargingRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        PlatformBrandEndpoints.ChangeAsync(dataSource, user, id, async (conn, tx, brand, userId) =>
        {
            if (brand.AgreedAt is null)
            {
                return PlatformBrandEndpoints.Conflict("not_agreed", "Its owner hasn't agreed to the price yet, so nothing is charged.");
            }

            if (brand.StopsOn is not null)
            {
                return PlatformBrandEndpoints.Conflict("stopped", "Charging this brand stops already.");
            }

            var stopsOn = request.LastDay?.AddDays(1);
            if (stopsOn is null || stopsOn < brand.Month || stopsOn > brand.Today.AddYears(1))
            {
                return EndpointHelpers.Invalid(nameof(request.LastDay), "Choose a day from the end of last month on.");
            }

            await using (var check = EndpointHelpers.Sql(conn, tx,
                "select exists (select 1 from public.platform_fee_breaks where organization_id = @org_id and resumes_on <> stops_on and resumes_on > @day)"))
            {
                check.Parameters.AddTyped("org_id", NpgsqlDbType.Uuid, id).AddTyped("day", NpgsqlDbType.Date, stopsOn);
                if (await check.ExecuteScalarAsync(cancellationToken) is true)
                {
                    return EndpointHelpers.Invalid(nameof(request.LastDay), "Choose a day after it started again.");
                }
            }

            await using var stop = EndpointHelpers.Sql(conn, tx,
                "insert into public.platform_fee_breaks (organization_id, stops_on, stopped_by) values (@org_id, @day, @user_id)");
            stop.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, id).AddTyped("day", NpgsqlDbType.Date, stopsOn).AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await stop.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>A brand comes back, or never left: from the day it stopped, it's as if nothing happened.</summary>
    private static Task<IResult> ResumeAsync(
        Guid id, ResumeChargingRequest request, ClaimsPrincipal user, [FromServices] NpgsqlDataSource dataSource, CancellationToken cancellationToken) =>
        PlatformBrandEndpoints.ChangeAsync(dataSource, user, id, async (conn, tx, brand, userId) =>
        {
            if (brand.StopsOn is not { } stopped || brand.ResumesOn is not null)
            {
                return PlatformBrandEndpoints.Conflict("not_stopped", "This brand is charged already.");
            }

            var from = stopped > brand.Month ? stopped : brand.Month;
            if (request.FirstDay is not { } day || day < from || day > brand.Today.AddYears(1))
            {
                return EndpointHelpers.Invalid(nameof(request.FirstDay), "Choose a day in this month or later, after it stopped.");
            }

            await using var resume = EndpointHelpers.Sql(conn, tx, """
                update public.platform_fee_breaks set resumes_on = @day, resumed_by = @user_id, resumed_at = now()
                where organization_id = @org_id and resumes_on is null
                """);
            resume.Parameters
                .AddTyped("org_id", NpgsqlDbType.Uuid, id).AddTyped("day", NpgsqlDbType.Date, day).AddTyped("user_id", NpgsqlDbType.Uuid, userId);
            await resume.ExecuteNonQueryAsync(cancellationToken);
            return null;
        }, cancellationToken);

    /// <summary>Changes one bill's payments while nobody else can, and answers with how the bill is then.</summary>
    private static Task<IResult> PaymentAsync(
        NpgsqlDataSource dataSource, ClaimsPrincipal user, Guid id, Guid billId,
        Func<NpgsqlConnection, NpgsqlTransaction, PlatformBill, Guid?, DateOnly, Task<IResult?>> change, CancellationToken cancellationToken)
    {
        var userId = OrganizationAuthorization.CallerId(user);
        return EndpointHelpers.ExecuteAsCallerAsync(dataSource, userId, async (conn, tx) =>
        {
            await PlatformFees.LockAsync(conn, tx, id, cancellationToken);
            if (await PlatformFees.LoadAsync(conn, tx, id, cancellationToken) is not { } brand
                || await PlatformBills.FindAsync(conn, tx, id, billId, cancellationToken) is not { } bill)
            {
                return BrandBillEndpoints.NoBill();
            }

            return await change(conn, tx, bill, userId, brand.Today)
                   ?? await BrandBillEndpoints.BillAsync(conn, tx, id, billId, isTeam: true, cancellationToken);
        }, cancellationToken);
    }

    private static void AddPayment(NpgsqlCommand command, Guid organizationId, Guid billId, Guid paymentId, Guid? userId) => command.Parameters
        .AddTyped("id", NpgsqlDbType.Uuid, billId).AddTyped("org_id", NpgsqlDbType.Uuid, organizationId)
        .AddTyped("payment_id", NpgsqlDbType.Uuid, paymentId).AddTyped("user_id", NpgsqlDbType.Uuid, userId);

    private static IResult Changed() => PlatformBrandEndpoints.Conflict("changed", "Somebody changed this payment. Look at it again.");
}

public sealed record MarkPaidRequest
{
    /// <summary>The payment the brand told us about. Null for one our team writes down itself.</summary>
    public Guid? PaymentId { get; init; }

    public decimal? Amount { get; init; }

    public decimal? TaxKeptBack { get; init; }

    /// <summary>upi, bank, cash or other.</summary>
    public string? Method { get; init; }

    public string? Reference { get; init; }

    public DateOnly? PaidOn { get; init; }
}

public sealed record AddBillExtraRequest
{
    /// <summary>setup, extra or off.</summary>
    public string? Kind { get; init; }

    /// <summary>What it's for. The brand reads it on its bill.</summary>
    public string? Label { get; init; }

    /// <summary>Before GST, and never below zero.</summary>
    public decimal? Amount { get; init; }
}

public sealed record StopChargingRequest
{
    /// <summary>The last day that counts.</summary>
    public DateOnly? LastDay { get; init; }
}

public sealed record ResumeChargingRequest
{
    /// <summary>The first day that counts again.</summary>
    public DateOnly? FirstDay { get; init; }
}
