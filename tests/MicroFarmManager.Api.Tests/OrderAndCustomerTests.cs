using MicroFarmManager.Api.Endpoints;
using MicroFarmManager.Infrastructure.Persistence;
using Xunit;

namespace MicroFarmManager.Api.Tests;

public sealed class OrderAndCustomerValidationTests
{
    [Theory]
    [InlineData("restaurant", true)]
    [InlineData("grocery_retail", true)]
    [InlineData("distributor_wholesale", true)]
    [InlineData("direct_consumer", true)]
    [InlineData("unknown_type", false)]
    public void CustomerTypeParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<CustomerType>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("draft", true)]
    [InlineData("confirmed", true)]
    [InlineData("in_preparation", true)]
    [InlineData("packed", true)]
    [InlineData("out_for_delivery", true)]
    [InlineData("delivered", true)]
    [InlineData("cancelled", true)]
    [InlineData("invalid_status", false)]
    public void SalesOrderStatusParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<SalesOrderStatus>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("unfulfilled", true)]
    [InlineData("partially_allocated", true)]
    [InlineData("allocated", true)]
    [InlineData("partially_fulfilled", true)]
    [InlineData("fulfilled", true)]
    [InlineData("cancelled", true)]
    [InlineData("bad_fulfillment", false)]
    public void FulfillmentStatusParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<OrderFulfillmentStatus>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Theory]
    [InlineData("due_on_receipt", true)]
    [InlineData("prepaid", true)]
    [InlineData("net", true)]
    [InlineData("cod", true)]
    [InlineData("custom", true)]
    [InlineData("net30_invalid", false)]
    public void PaymentTermsTypeParsingValidatesValues(string input, bool isValid)
    {
        var result = PgEnum.TryParse<PaymentTermsType>(input, out _);
        Assert.Equal(isValid, result);
    }

    [Fact]
    public void CustomerResponseMapsAllFields()
    {
        var record = new CustomerRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            Name = "The French Bistro",
            AccountNumber = "CUST-001",
            CustomerType = CustomerType.Restaurant,
            CompanyName = "Bistro Group LLC",
            ContactName = "Chef Pierre",
            Email = "pierre@bistro.com",
            Phone = "+15551234567",
            BillingEmail = "ap@bistro.com",
            Currency = "USD",
            PaymentTerms = PaymentTermsType.Net,
            PaymentTermsDays = 30,
            CreditLimit = 5000m,
            StandardDiscountPercent = 10m,
            TaxIdentifier = "TAX-998877",
            IsTaxExempt = false,
            DeliveryAddressLine1 = "123 Culinary Way",
            DeliveryAddressLine2 = "Kitchen entrance",
            DeliveryCity = "Seattle",
            DeliveryStateProvince = "WA",
            DeliveryPostalCode = "98101",
            DeliveryCountry = "US",
            DeliveryRouteCode = "ROUTE-N",
            DeliveryInstructions = "Call chef on arrival",
            BillingAddressSameAsDelivery = true,
            Notes = "Prefers delivery before 10 AM",
            IsActive = true,
            CreatedAt = DateTimeOffset.Parse("2026-11-01T08:15:00Z"),
            UpdatedAt = DateTimeOffset.Parse("2026-11-14T18:38:25Z"),
        };

        var response = CustomerResponse.From(record);

        Assert.Equal(record.Id, response.Id);
        Assert.Equal("The French Bistro", response.Name);
        Assert.Equal("restaurant", response.CustomerType);
        Assert.Equal("net", response.PaymentTerms);
        Assert.Equal((short?)30, response.PaymentTermsDays);
        Assert.Equal(5000m, response.CreditLimit);
        Assert.Equal(10m, response.StandardDiscountPercent);
        Assert.True(response.IsActive);
        Assert.Equal(record.CreatedAt, response.CreatedAt);
        Assert.Equal(record.UpdatedAt, response.UpdatedAt);
    }

    [Fact]
    public void OrderSummaryResponseMapsFieldsCorrectly()
    {
        var record = new SalesOrderRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = Guid.NewGuid(),
            FacilityId = Guid.NewGuid(),
            CustomerId = Guid.NewGuid(),
            OrderNumber = "SO-20261001-A1B2",
            Status = SalesOrderStatus.Confirmed,
            FulfillmentStatus = OrderFulfillmentStatus.PartiallyAllocated,
            PaymentStatus = OrderPaymentStatus.Pending,
            OrderDate = new DateOnly(2026, 9, 26),
            TargetDeliveryDate = new DateOnly(2026, 10, 1),
            Currency = "USD",
            SubtotalAmount = 250m,
            DiscountAmount = 25m,
            TaxAmount = 18m,
            TotalAmount = 243m,
            DeliveryRecipientName = "Chef Mario",
            DeliveryCity = "Portland",
            DeliveryRouteCode = "ROUTE-A",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        var summary = OrderSummaryResponse.From(record, "Trattoria Mario");

        Assert.Equal(record.Id, summary.Id);
        Assert.Equal("SO-20261001-A1B2", summary.OrderNumber);
        Assert.Equal("Trattoria Mario", summary.CustomerName);
        Assert.Equal("confirmed", summary.Status);
        Assert.Equal("partially_allocated", summary.FulfillmentStatus);
        Assert.Equal("pending", summary.PaymentStatus);
        Assert.Equal(243m, summary.TotalAmount);
    }
}
