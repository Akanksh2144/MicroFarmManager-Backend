using System.Security.Claims;
using MicroFarmManager.Application.Abstractions;
using MicroFarmManager.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

using MicroFarmManager.Api.Security;

namespace MicroFarmManager.Api.Endpoints;

/// <summary>
/// Customer management API for chefs, retail stores, distributors and direct consumers.
/// Tenant isolation is enforced automatically via EF Core global query filters.
/// </summary>
public static class CustomerEndpoints
{
    public static IEndpointRouteBuilder MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/customers").RequireAuthorization().RequireActiveMember();

        group.MapGet("/", async (
            [FromServices] MicroFarmDbContext db,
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
                .Take(200)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            return Results.Ok(customers.Select(CustomerResponse.From).ToList());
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

            return customer is null
                ? Results.NotFound()
                : Results.Ok(CustomerResponse.From(customer));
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

            if (!string.IsNullOrWhiteSpace(request.PaymentTerms)
                && !PgEnum.TryParse<PaymentTermsType>(request.PaymentTerms, out _))
            {
                return EndpointHelpers.Invalid(
                    nameof(request.PaymentTerms),
                    $"Unknown payment terms. Expected one of: {string.Join(", ", PgEnum.Labels<PaymentTermsType>())}.");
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

            Guid.TryParse(user.FindFirstValue("sub"), out var userId);

            var customer = new CustomerRecord
            {
                Id = Guid.NewGuid(),
                OrganizationId = tenant.FarmId.Value,
                Name = request.Name.Trim(),
                AccountNumber = string.IsNullOrWhiteSpace(request.AccountNumber) ? null : request.AccountNumber.Trim().ToLowerInvariant(),
                CustomerType = PgEnum.ParseOrDefault(request.CustomerType, CustomerType.Restaurant),
                CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim(),
                ContactName = string.IsNullOrWhiteSpace(request.ContactName) ? null : request.ContactName.Trim(),
                Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim().ToLowerInvariant(),
                Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(),
                BillingEmail = string.IsNullOrWhiteSpace(request.BillingEmail) ? null : request.BillingEmail.Trim().ToLowerInvariant(),
                Currency = currency,
                PaymentTerms = PgEnum.ParseOrDefault(request.PaymentTerms, PaymentTermsType.DueOnReceipt),
                PaymentTermsDays = request.PaymentTermsDays,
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
                Notes = request.Notes?.Trim(),
                IsActive = true,
                UpdatedByUserId = userId != Guid.Empty ? userId : null,
            };

            db.Customers.Add(customer);

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Created($"/api/v1/customers/{customer.Id}", CustomerResponse.From(customer)),
                cancellationToken).ConfigureAwait(false);
        })
        .WithName("CreateCustomer")
        .RequirePermission("customers:manage");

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

            if (request.PaymentTerms is not null)
            {
                if (!PgEnum.TryParse<PaymentTermsType>(request.PaymentTerms, out var paymentTerms))
                {
                    return EndpointHelpers.Invalid(
                        nameof(request.PaymentTerms),
                        $"Unknown payment terms. Expected one of: {string.Join(", ", PgEnum.Labels<PaymentTermsType>())}.");
                }
                customer.PaymentTerms = paymentTerms;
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

            if (request.AccountNumber is not null) customer.AccountNumber = string.IsNullOrWhiteSpace(request.AccountNumber) ? null : request.AccountNumber.Trim().ToLowerInvariant();
            if (request.CompanyName is not null) customer.CompanyName = string.IsNullOrWhiteSpace(request.CompanyName) ? null : request.CompanyName.Trim();
            if (request.ContactName is not null) customer.ContactName = string.IsNullOrWhiteSpace(request.ContactName) ? null : request.ContactName.Trim();
            if (request.Email is not null) customer.Email = string.IsNullOrWhiteSpace(request.Email) ? null : request.Email.Trim().ToLowerInvariant();
            if (request.Phone is not null) customer.Phone = string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim();
            if (request.BillingEmail is not null) customer.BillingEmail = string.IsNullOrWhiteSpace(request.BillingEmail) ? null : request.BillingEmail.Trim().ToLowerInvariant();
            if (request.PaymentTermsDays.HasValue) customer.PaymentTermsDays = request.PaymentTermsDays;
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
            if (request.Notes is not null) customer.Notes = request.Notes.Trim();
            if (request.IsActive.HasValue) customer.IsActive = request.IsActive.Value;

            if (Guid.TryParse(user.FindFirstValue("sub"), out var userId) && userId != Guid.Empty)
            {
                customer.UpdatedByUserId = userId;
            }

            return await EndpointHelpers.SaveAsync(
                db,
                () => Results.Ok(CustomerResponse.From(customer)),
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
    public string? Notes { get; init; }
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
    public string? Notes { get; init; }
    public bool? IsActive { get; init; }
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
    bool IsActive)
{
    public static CustomerResponse From(CustomerRecord record) => new(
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
        record.IsActive);
}
