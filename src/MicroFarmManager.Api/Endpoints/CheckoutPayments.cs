namespace MicroFarmManager.Api.Endpoints;

/// <param name="Provider">razorpay or stripe; by default Razorpay when the farm has it, else Stripe.</param>
public sealed record StartCheckoutRequest(string? Provider);

/// <param name="Provider">razorpay (the default) or stripe.</param>
/// <param name="SessionId">The Stripe Checkout Session id, for stripe.</param>
public sealed record VerifyCheckoutRequest(
    string? Provider,
    string? SessionId,
    string? RazorpayOrderId,
    string? RazorpayPaymentId,
    string? RazorpaySignature);

/// <summary>
/// What the app needs to take the payment: for razorpay, what it passes to Razorpay Checkout;
/// for stripe, the Checkout page to open and the session id to verify afterwards.
/// </summary>
/// <param name="AmountMinor">In the currency's smallest unit (paise for INR).</param>
public sealed record CheckoutPaymentResponse(
    string Provider,
    decimal Amount,
    long AmountMinor,
    string Currency,
    string FarmName,
    string Description,
    string? Name,
    string? Email,
    string? Phone,
    string? KeyId = null,
    string? RazorpayOrderId = null,
    string? SessionId = null,
    string? CheckoutUrl = null);
