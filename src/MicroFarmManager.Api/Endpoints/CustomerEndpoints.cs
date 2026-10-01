using System.Security.Claims;
using System.Text.RegularExpressions;
using MicroFarmManager.Api.Security;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Customer management API for chefs, retail stores, distributors and direct consumers.
/// Tenant isolation is enforced automatically via EF Core global query filters.
/// </summary>
public static class CustomerEndpoints
{
    private const string AccountNumberError = "Account number must be 2-50 characters of letters, digits, '-' or '_'.";

    private const int MaxListRows = 500;

    public static IEndpointRouteBuilder MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/customers").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            HttpContext http,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            string? search,
            string? customerType,
            bool? includeInactive,
            CancellationToken cancellationToken) =>
        {
            var query = db.Customers.AsNoTracking();

            if (includeInactive != true)
            {
                query = query.Where(c => c.IsActive);
            }

            if (!string.IsNullOrWhiteSpace(customerType))
            {
                if (!PgEnum.TryParse<CustomerType>(customerType, out var parsedType))
                {
                    return EndpointHelpers.Invalid(
                        nameof(customerType),
                        $"Unknown customer type. Expected one of: {string.Join(", ", PgEnum.Labels<CustomerType>())}.");
                }
                query = query.Where(c => c.CustomerType == parsedType);
            }

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLower();
                query = query.Where(c =>
                    c.Name.ToLower().Contains(term)
                    || (c.CompanyName != null && c.CompanyName.ToLower().Contains(term))
                    || (c.ContactName != null && c.ContactName.ToLower().Contains(term))
                    || (c.Email != null && c.Email.ToLower().Contains(term))
                    || (c.AccountNumber != null && c.AccountNumber.ToLower().Contains(term)));
            }

            var customers = await query
                .OrderBy(c => c.Name)
                .Take(MaxListRows + 1)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            customers = EndpointPaging.Truncate(http, customers, MaxListRows);

            var deliveryDays = await LoadDeliveryDaysAsync(db, tenant.FarmId.Value, customers.Select(c => c.Id).ToArray(), cancellationToken).ConfigureAwait(false);
            return Results.Ok(customers.Select(c => CustomerResponse.From(c, deliveryDays.GetValueOrDefault(c.Id))).ToList());
        })
        .WithName("ListCustomers")
        .RequirePermission(ReadAccess.Customers);

        group.MapGet("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var customer = await db.Customers
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (customer is null)
            {
                return Results.NotFound();
            }

            var deliveryDays = await LoadDeliveryDaysAsync(db, customer.OrganizationId, [id], cancellationToken).ConfigureAwait(false);
            return Results.Ok(CustomerResponse.From(customer, deliveryDays.GetValueOrDefault(id)));
        })
        .WithName("GetCustomer")
        .RequirePermission(ReadAccess.Customers);

        group.MapPost("/", async (
            CreateCustomerRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            [FromServices] ITenantContext tenant,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return EndpointHelpers.Invalid(nameof(request.Name), "Name is required.");
            }

            if (!string.IsNullOrWhiteSpace(request.CustomerType)
                && !PgEnum.TryParse<CustomerType>(request.CustomerType, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.CustomerType),
                    $"Unknown customer type. Expected one of: {string.Join(", ", PgEnum.Labels<CustomerType>())}.");
            }

            var terms = CustomerPaymentTerms.Resolve(
                string.IsNullOrWhiteSpace(request.PaymentTerms) ? "due_on_receipt" : request.PaymentTerms,
                request.PaymentTermsDays);
            if (terms.Error is { } termsError)
            {
                return EndpointHelpers.Invalid(terms.Field!, termsError);
            }

            if (CustomerDeliveryDays.Normalize(request.PreferredDeliveryDays, out var preferredDays) is { } daysError)
            {
                return EndpointHelpers.Invalid(nameof(request.PreferredDeliveryDays), daysError);
            }

            var currency = string.IsNullOrWhiteSpace(request.Currency) ? "USD" : request.Currency.Trim().ToUpperInvariant();
            if (currency.Length != 3)
            {
                return EndpointHelpers.Invalid(nameof(request.Currency), "Currency must be a 3-letter ISO code.");
            }

            var deliveryCountry = string.IsNullOrWhiteSpace(request.DeliveryCountry) ? "US" : request.DeliveryCountry.Trim().ToUpperInvariant();
            if (deliveryCountry.Length != 2)
            {
                return EndpointHelpers.Invalid(nameof(request.DeliveryCountry), "Delivery country must be a 2-letter ISO code.");
            }

            var accountNumber = string.IsNullOrWhiteSpace(request.AccountNumber) ? null : EndpointHelpers.ToCode(request.AccountNumber);
            if (accountNumber is not null && !EndpointHelpers.IsValidCode(accountNumber))
            {
                return EndpointHelpers.Invalid(nameof(request.AccountNumber), AccountNumberError);
            }

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            var customer = new CustomerRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                AccountNumber = accountNumber,
                CustomerType = PgEnum.ParseOrDefault(request.CustomerType, CustomerType.Restaurant),
                CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim(),
                ContactName = string.IsNullOrWhiteSpace(request.ContactName) ? null : request.ContactName.Trim(),
                Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim().ToLowerInvariant(),
                Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(),
                BillingEmail = string.IsNullOrWhiteSpace(request.BillingEmail) ? null : request.BillingEmail.Trim().ToLowerInvariant(),
                Currency = currency,
                PaymentTerms = terms.Terms,
                PaymentTermsDays = terms.Days,
                CreditLimit = request.CreditLimit ?? 0m,
                StandardDiscountPercent = request.StandardDiscountPercent ?? 0m,
                TaxIdentifier = request.TaxIdentifier?.Trim(),
                IsTaxExempt = request.IsTaxExempt ?? false,
                DeliveryAddressLine1 = request.DeliveryAddressLine1?.Trim() ?? string.Empty,
                DeliveryAddressLine2 = request.DeliveryAddressLine2?.Trim(),
                DeliveryCity = request.DeliveryCity?.Trim() ?? string.Empty,
                DeliveryStateProvince = request.DeliveryStateProvince?.Trim(),
                DeliveryPostalCode = request.DeliveryPostalCode?.Trim() ?? string.Empty,
                DeliveryCountry = deliveryCountry,
                DeliveryRouteCode = request.DeliveryRouteCode?.Trim(),
                DeliveryInstructions = request.DeliveryInstructions?.Trim(),
                BillingAddressSameAsDelivery = request.BillingAddressSameAsDelivery ?? true,
                TaxExemptCertificateNumber = Blank(request.TaxExemptCertificateNumber),
                BillingAddressLine1 = Blank(request.BillingAddressLine1),
                BillingAddressLine2 = Blank(request.BillingAddressLine2),
                BillingCity = Blank(request.BillingCity),
                BillingStateProvince = Blank(request.BillingStateProvince),
                BillingPostalCode = Blank(request.BillingPostalCode),
                BillingCountry = Blank(request.BillingCountry)?.ToUpperInvariant(),
                Notes = request.Notes?.Trim(),
                IsActive = true,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };

            if (ValidateTaxAndBilling(customer) is { } invalid)
            {
                return invalid;
            }

            db.Customers.Add(customer);

            return await SaveWithDeliveryDaysAsync(
                db,
                customer,
                preferredDays,
                days => Results.Created($"/api/v1/customers/{customer.Id}", CustomerResponse.From(customer, days)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateCustomer")
        .RequirePermission("customers:manage")
        .WithIdempotency();

        group.MapPatch("/{id:guid}", async (
            Guid id,
            UpdateCustomerRequest request,
            ClaimsPrincipal user,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var customer = await db.Customers
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (customer is null)
            {
                return Results.NotFound();
            }

            if (request.Name is not null)
            {
                if (string.IsNullOrWhiteSpace(request.Name))
                {
                    return EndpointHelpers.Invalid(nameof(request.Name), "Name cannot be empty.");
                }
                customer.Name = request.Name.Trim();
            }

            if (request.CustomerType is not null)
            {
                if (!PgEnum.TryParse<CustomerType>(request.CustomerType, out var customerType))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.CustomerType),
                        $"Unknown customer type. Expected one of: {string.Join(", ", PgEnum.Labels<CustomerType>())}.");
                }
                customer.CustomerType = customerType;
            }

            if (request.PaymentTerms is not null || request.PaymentTermsDays.HasValue)
            {
                var terms = CustomerPaymentTerms.Resolve(
                    request.PaymentTerms ?? PgEnum.Label(customer.PaymentTerms),
                    request.PaymentTermsDays ?? (request.PaymentTerms is null ? null : customer.PaymentTermsDays));
                if (terms.Error is { } termsError)
                {
                    return EndpointHelpers.Invalid(terms.Field!, termsError);
                }

                customer.PaymentTerms = terms.Terms;
                customer.PaymentTermsDays = terms.Days;
            }

            if (CustomerDeliveryDays.Normalize(request.PreferredDeliveryDays, out var preferredDays) is { } daysError)
            {
                return EndpointHelpers.Invalid(nameof(request.PreferredDeliveryDays), daysError);
            }

            if (request.Currency is not null)
            {
                var currency = request.Currency.Trim().ToUpperInvariant();
                if (currency.Length != 3)
                {
                    return EndpointHelpers.Invalid(nameof(request.Currency), "Currency must be a 3-letter ISO code.");
                }
                customer.Currency = currency;
            }

            if (request.DeliveryCountry is not null)
            {
                var country = request.DeliveryCountry.Trim().ToUpperInvariant();
                if (country.Length != 2)
                {
                    return EndpointHelpers.Invalid(nameof(request.DeliveryCountry), "Delivery country must be a 2-letter ISO code.");
                }
                customer.DeliveryCountry = country;
            }

            if (request.AccountNumber is not null)
            {
                var accountNumber = string.IsNullOrWhiteSpace(request.AccountNumber) ? null : EndpointHelpers.ToCode(request.AccountNumber);
                if (accountNumber is not null && !EndpointHelpers.IsValidCode(accountNumber))
                {
                    return EndpointHelpers.Invalid(nameof(request.AccountNumber), AccountNumberError);
                }
                customer.AccountNumber = accountNumber;
            }
            if (request.CompanyName is not null) customer.CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim();
            if (request.ContactName is not null) customer.ContactName = string.IsNullOrWhiteSpace(request.ContactName) ? null : request.ContactName.Trim();
            if (request.Email is not null) customer.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim().ToLowerInvariant();
            if (request.Phone is not null) customer.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim();
            if (request.BillingEmail is not null) customer.BillingEmail = string.IsNullOrWhiteSpace(request.BillingEmail) ? null : request.BillingEmail.Trim().ToLowerInvariant();
            if (request.CreditLimit.HasValue) customer.CreditLimit = request.CreditLimit.Value;
            if (request.StandardDiscountPercent.HasValue) customer.StandardDiscountPercent = request.StandardDiscountPercent.Value;
            if (request.TaxIdentifier is not null) customer.TaxIdentifier = request.TaxIdentifier.Trim();
            if (request.IsTaxExempt.HasValue) customer.IsTaxExempt = request.IsTaxExempt.Value;
            if (request.DeliveryAddressLine1 is not null) customer.DeliveryAddressLine1 = request.DeliveryAddressLine1.Trim();
            if (request.DeliveryAddressLine2 is not null) customer.DeliveryAddressLine2 = request.DeliveryAddressLine2.Trim();
            if (request.DeliveryCity is not null) customer.DeliveryCity = request.DeliveryCity.Trim();
            if (request.DeliveryStateProvince is not null) customer.DeliveryStateProvince = request.DeliveryStateProvince.Trim();
            if (request.DeliveryPostalCode is not null) customer.DeliveryPostalCode = request.DeliveryPostalCode.Trim();
            if (request.DeliveryRouteCode is not null) customer.DeliveryRouteCode = request.DeliveryRouteCode.Trim();
            if (request.DeliveryInstructions is not null) customer.DeliveryInstructions = request.DeliveryInstructions.Trim();
            if (request.BillingAddressSameAsDelivery.HasValue) customer.BillingAddressSameAsDelivery = request.BillingAddressSameAsDelivery.Value;
            if (request.TaxExemptCertificateNumber is not null) customer.TaxExemptCertificateNumber = Blank(request.TaxExemptCertificateNumber);
            if (request.BillingAddressLine1 is not null) customer.BillingAddressLine1 = Blank(request.BillingAddressLine1);
            if (request.BillingAddressLine2 is not null) customer.BillingAddressLine2 = Blank(request.BillingAddressLine2);
            if (request.BillingCity is not null) customer.BillingCity = Blank(request.BillingCity);
            if (request.BillingStateProvince is not null) customer.BillingStateProvince = Blank(request.BillingStateProvince);
            if (request.BillingPostalCode is not null) customer.BillingPostalCode = Blank(request.BillingPostalCode);
            if (request.BillingCountry is not null) customer.BillingCountry = Blank(request.BillingCountry)?.ToUpperInvariant();
            if (request.Notes is not null) customer.Notes = request.Notes.Trim();
            if (request.IsActive.HasValue) customer.IsActive = request.IsActive.Value;

            if (ValidateTaxAndBilling(customer) is { } invalid)
            {
                return invalid;
            }

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                customer.UpdatedByUserId = userId;
            }

            return await SaveWithDeliveryDaysAsync(
                db,
                customer,
                preferredDays,
                days => Results.Ok(CustomerResponse.From(customer, days)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("UpdateCustomer")
        .RequirePermission("customers:manage");

        group.MapDelete("/{id:guid}", async (
            Guid id,
            [FromServices] MicroFarmDbContext db,
            CancellationToken cancellationToken) =>
        {
            var customer = await db.Customers
                .FirstOrDefaultAsync(c => c.Id == id, cancellationToken)
                .ConfigureAwait(false);

            if (customer is null)
            {
                return Results.NotFound();
            }

            var hasOrders = await db.SalesOrders
                .AnyAsync(o => o.CustomerId == id, cancellationToken)
                .ConfigureAwait(false);

            if (hasOrders)
            {
                // Soft deactivate to preserve historical order references
                customer.IsActive = false;
            }
            else
            {
                db.Customers.Remove(customer);
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.NoContent(),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("DeleteCustomer")
        .RequirePermission("customers:manage");

        return app;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static async Task<Dictionary<Guid, IReadOnlyList<int>>> LoadDeliveryDaysAsync(
        MicroFarmDbContext db,
        Guid organizationId,
        Guid[] customerIds,
        CancellationToken cancellationToken)
    {
        if (customerIds.Length == 0)
        {
            return [];
        }

        var rows = await db.Database
            .SqlQuery<CustomerDeliveryDaysRow>($$"""
                select id as "Id", coalesce(preferred_delivery_days, '{}')::int[] as "Days"
                from public.customers
                where id = any({{customerIds}}) and organization_id = {{organizationId}}
                """)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.Id, r => (IReadOnlyList<int>)r.Days.Order().ToArray());
    }

    /// <summary>
    /// preferred_delivery_days is not mapped on CustomerRecord, so it is written
    /// with raw SQL in the same transaction as the entity save.
    /// </summary>
    private static async Task<IResult> SaveWithDeliveryDaysAsync(
        MicroFarmDbContext db,
        CustomerRecord customer,
        short[]? preferredDays,
        Func<IReadOnlyList<int>?, IResult> onSuccess,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var saved = await EndpointHelpers.SaveAsync(db, () => Results.Ok(), cancellationToken).ConfigureAwait(false);
        if (!EndpointHelpers.IsSuccess(saved))
        {
            return saved;
        }

        try
        {
            if (preferredDays is not null)
            {
                await db.Database
                    .ExecuteSqlInterpolatedAsync(
                        $"update public.customers set preferred_delivery_days = {preferredDays} where id = {customer.Id} and organization_id = {customer.OrganizationId}",
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            var days = await LoadDeliveryDaysAsync(db, customer.OrganizationId, [customer.Id], cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return onSuccess(days.GetValueOrDefault(customer.Id));
        }
        catch (PostgresException postgres)
        {
            return EndpointHelpers.DatabaseProblem(postgres);
        }
    }

    /// <summary>Mirrors chk_customers_tax_exemption and chk_customers_billing_address.</summary>
    private static IResult? ValidateTaxAndBilling(CustomerRecord customer)
    {
        if (customer.IsTaxExempt && customer.TaxExemptCertificateNumber is null)
        {
            return EndpointHelpers.Invalid(
                nameof(CustomerRecord.TaxExemptCertificateNumber),
                "Tax-exempt customers need a tax exemption certificate number.");
        }

        if (!customer.BillingAddressSameAsDelivery
            && (customer.BillingAddressLine1 is null || customer.BillingCity is null
                || customer.BillingPostalCode is null || customer.BillingCountry is null))
        {
            return EndpointHelpers.Invalid(
                nameof(CustomerRecord.BillingAddressLine1),
                "A separate billing address needs line 1, city, postal code and country.");
        }

        if (customer.BillingCountry is { Length: not 2 })
        {
            return EndpointHelpers.Invalid(nameof(CustomerRecord.BillingCountry), "Billing country must be a 2-letter ISO code.");
        }

        return null;
    }
}

public sealed record CreateCustomerRequest
{
    public string Name { get; init; } = string.Empty;
    public string? AccountNumber { get; init; }
    public string? CustomerType { get; init; }
    public string? CompanyName { get; init; }
    public string? ContactName { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public string? BillingEmail { get; init; }
    public string? Currency { get; init; }
    public string? PaymentTerms { get; init; }
    public short? PaymentTermsDays { get; init; }
    public decimal? CreditLimit { get; init; }
    public decimal? StandardDiscountPercent { get; init; }
    public string? TaxIdentifier { get; init; }
    public bool? IsTaxExempt { get; init; }
    public string? DeliveryAddressLine1 { get; init; }
    public string? DeliveryAddressLine2 { get; init; }
    public string? DeliveryCity { get; init; }
    public string? DeliveryStateProvince { get; init; }
    public string? DeliveryPostalCode { get; init; }
    public string? DeliveryCountry { get; init; }
    public string? DeliveryRouteCode { get; init; }
    public string? DeliveryInstructions { get; init; }
    public bool? BillingAddressSameAsDelivery { get; init; }
    public string? TaxExemptCertificateNumber { get; init; }
    public string? BillingAddressLine1 { get; init; }
    public string? BillingAddressLine2 { get; init; }
    public string? BillingCity { get; init; }
    public string? BillingStateProvince { get; init; }
    public string? BillingPostalCode { get; init; }
    public string? BillingCountry { get; init; }
    public string? Notes { get; init; }
    public List<int>? PreferredDeliveryDays { get; init; }
}

public sealed record PaymentTermsResult(PaymentTermsType Terms, short? Days, string? Field = null, string? Error = null);

/// <summary>
/// Mirrors chk_customers_payment_net_days: net terms need a day count.
/// "net30" / "net_30" style shorthand is accepted as net with that many days;
/// prepaid, cod and due_on_receipt carry no day count.
/// </summary>
public static partial class CustomerPaymentTerms
{
    public const int MaxDays = 365;

    public static readonly string ValidValues = string.Join(", ", PgEnum.Labels<PaymentTermsType>());

    public static PaymentTermsResult Resolve(string terms, short? days)
    {
        var normalized = terms.Trim().ToLowerInvariant();
        if (NetShorthand().Match(normalized) is { Success: true } shorthand)
        {
            normalized = "net";
            days ??= short.Parse(shorthand.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!PgEnum.TryParse<PaymentTermsType>(normalized, out var parsed))
        {
            return new(default, null, "PaymentTerms", $"Unknown payment terms. Expected one of: {ValidValues}.");
        }

        if (days is < 1 or > MaxDays)
        {
            return new(parsed, null, "PaymentTermsDays", $"Payment terms days must be between 1 and {MaxDays}.");
        }

        return parsed switch
        {
            PaymentTermsType.Net when days is null =>
                new(parsed, null, "PaymentTermsDays", "Net payment terms need paymentTermsDays."),
            PaymentTermsType.Net or PaymentTermsType.Custom => new(parsed, days),
            _ => new(parsed, null),
        };
    }

    [GeneratedRegex("^net[ _-]?([0-9]{1,3})$")]
    private static partial Regex NetShorthand();
}

/// <summary>Mirrors chk_customers_delivery_days: unique weekday numbers 0 (Sunday) to 6 (Saturday).</summary>
public static class CustomerDeliveryDays
{
    public static string? Normalize(IReadOnlyCollection<int>? days, out short[]? normalized)
    {
        normalized = null;
        if (days is null)
        {
            return null;
        }

        if (days.Any(d => d is < 0 or > 6))
        {
            return "Delivery days must be weekday numbers from 0 (Sunday) to 6 (Saturday).";
        }

        normalized = days.Distinct().Order().Select(d => (short)d).ToArray();
        return null;
    }
}

internal sealed class CustomerDeliveryDaysRow
{
    public Guid Id { get; set; }
    public int[] Days { get; set; } = [];
}

public sealed record UpdateCustomerRequest
{
    public string? Name { get; init; }
    public string? AccountNumber { get; init; }
    public string? CustomerType { get; init; }
    public string? CompanyName { get; init; }
    public string? ContactName { get; init; }
    public string? Email { get; init; }
    public string? Phone { get; init; }
    public string? BillingEmail { get; init; }
    public string? Currency { get; init; }
    public string? PaymentTerms { get; init; }
    public short? PaymentTermsDays { get; init; }
    public decimal? CreditLimit { get; init; }
    public decimal? StandardDiscountPercent { get; init; }
    public string? TaxIdentifier { get; init; }
    public bool? IsTaxExempt { get; init; }
    public string? DeliveryAddressLine1 { get; init; }
    public string? DeliveryAddressLine2 { get; init; }
    public string? DeliveryCity { get; init; }
    public string? DeliveryStateProvince { get; init; }
    public string? DeliveryPostalCode { get; init; }
    public string? DeliveryCountry { get; init; }
    public string? DeliveryRouteCode { get; init; }
    public string? DeliveryInstructions { get; init; }
    public bool? BillingAddressSameAsDelivery { get; init; }
    public string? TaxExemptCertificateNumber { get; init; }
    public string? BillingAddressLine1 { get; init; }
    public string? BillingAddressLine2 { get; init; }
    public string? BillingCity { get; init; }
    public string? BillingStateProvince { get; init; }
    public string? BillingPostalCode { get; init; }
    public string? BillingCountry { get; init; }
    public string? Notes { get; init; }
    public bool? IsActive { get; init; }
    public List<int>? PreferredDeliveryDays { get; init; }
}

public sealed record CustomerResponse(
    Guid Id,
    string Name,
    string? AccountNumber,
    string CustomerType,
    string? CompanyName,
    string? ContactName,
    string? Email,
    string? Phone,
    string? BillingEmail,
    string Currency,
    string PaymentTerms,
    short? PaymentTermsDays,
    decimal CreditLimit,
    decimal StandardDiscountPercent,
    string? TaxIdentifier,
    bool IsTaxExempt,
    string DeliveryAddressLine1,
    string? DeliveryAddressLine2,
    string DeliveryCity,
    string? DeliveryStateProvince,
    string DeliveryPostalCode,
    string DeliveryCountry,
    string? DeliveryRouteCode,
    string? DeliveryInstructions,
    bool BillingAddressSameAsDelivery,
    string? Notes,
    bool IsActive,
    string? TaxExemptCertificateNumber,
    string? BillingAddressLine1,
    string? BillingAddressLine2,
    string? BillingCity,
    string? BillingStateProvince,
    string? BillingPostalCode,
    string? BillingCountry,
    IReadOnlyList<int> PreferredDeliveryDays)
{
    public static CustomerResponse From(CustomerRecord record, IReadOnlyList<int>? preferredDeliveryDays = null) => new(
        record.Id,
        record.Name,
        record.AccountNumber,
        PgEnum.Label(record.CustomerType),
        record.CompanyName,
        record.ContactName,
        record.Email,
        record.Phone,
        record.BillingEmail,
        record.Currency,
        PgEnum.Label(record.PaymentTerms),
        record.PaymentTermsDays,
        record.CreditLimit,
        record.StandardDiscountPercent,
        record.TaxIdentifier,
        record.IsTaxExempt,
        record.DeliveryAddressLine1,
        record.DeliveryAddressLine2,
        record.DeliveryCity,
        record.DeliveryStateProvince,
        record.DeliveryPostalCode,
        record.DeliveryCountry,
        record.DeliveryRouteCode,
        record.DeliveryInstructions,
        record.BillingAddressSameAsDelivery,
        record.Notes,
        record.IsActive,
        record.TaxExemptCertificateNumber,
        record.BillingAddressLine1,
        record.BillingAddressLine2,
        record.BillingCity,
        record.BillingStateProvince,
        record.BillingPostalCode,
        record.BillingCountry,
        preferredDeliveryDays ?? []);
}
