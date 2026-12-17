namespace Meterly.Billing.Checkout;

/// <summary>
/// Everything needed to create a Checkout Session, in our vocabulary rather than Stripe's.
/// </summary>
/// <remarks>
/// WHY this record exists instead of handing <c>SessionCreateOptions</c> around: it is the
/// seam. The Stripe SDK's <c>SessionService</c> is a concrete class with no interface, so
/// any code that talks to it directly can only be tested by making a real network call.
/// Putting our own shape on both sides of the boundary means the web layer depends on
/// something we can substitute, and the only untestable code is the thin adapter itself.
///
/// It also keeps the SDK's shape from leaking upward. <c>SessionCreateOptions</c> has
/// well over a hundred properties covering payment methods, tax, shipping and locales that
/// Meterly has no opinion about. Narrowing to the eight fields we actually set means a
/// reader can see the entire decision surface in one screen.
/// </remarks>
/// <param name="AttemptId">Our CheckoutAttempt id, echoed back by Stripe for correlation.</param>
/// <param name="StripeCustomerId">The existing Stripe customer, if they have one.</param>
/// <param name="CustomerEmail">Used only when there is no Stripe customer yet.</param>
/// <param name="PriceId">The price to charge, from server configuration.</param>
/// <param name="PlanKey">Carried into metadata so the webhook can read it without a join.</param>
/// <param name="TrialDays">Zero means no trial.</param>
/// <param name="SuccessUrl">Where Stripe returns the customer on success.</param>
/// <param name="CancelUrl">Where Stripe returns them if they back out.</param>
/// <param name="IdempotencyKey">Derived from the attempt row. See CheckoutAttempt.</param>
public sealed record CheckoutSessionRequest(
    Guid AttemptId,
    string? StripeCustomerId,
    string CustomerEmail,
    string PriceId,
    string PlanKey,
    int TrialDays,
    string SuccessUrl,
    string CancelUrl,
    string IdempotencyKey);

/// <summary>What Stripe gave back, narrowed to the two fields we store or use.</summary>
/// <param name="SessionId">The <c>cs_test_...</c> id. Recorded on the attempt.</param>
/// <param name="RedirectUrl">Stripe's hosted payment page for this session.</param>
public sealed record CheckoutSessionResult(string SessionId, string RedirectUrl);

/// <summary>
/// Creates Stripe Checkout Sessions. Implemented once for real and once as a fake.
/// </summary>
public interface ICheckoutSessionGateway
{
    Task<CheckoutSessionResult> CreateAsync(
        CheckoutSessionRequest request,
        CancellationToken cancellationToken);
}
