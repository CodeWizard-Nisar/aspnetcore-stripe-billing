namespace Meterly.Billing.Checkout;

/// <summary>
/// Stands in when no Stripe secret key is configured.
/// </summary>
/// <remarks>
/// WHY a throwing implementation rather than registering nothing: a missing registration
/// fails at request time with "unable to resolve ICheckoutSessionGateway", which reads as
/// a wiring bug and sends the reader into the DI container. This says what is actually
/// wrong and how to fix it.
///
/// WHY it throws at all, when it could return a failure result: the endpoint checks
/// <c>StripeOptions.IsConfigured</c> and returns 503 before it gets here, so reaching this
/// code means that guard was removed or bypassed. A loud failure is correct for a state
/// that should be unreachable — a quiet one would let a half-wired deployment look healthy.
/// </remarks>
public sealed class UnconfiguredCheckoutSessionGateway : ICheckoutSessionGateway
{
    public Task<CheckoutSessionResult> CreateAsync(
        CheckoutSessionRequest request,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException(
            "Stripe is not configured, so no Checkout Session can be created. Set the " +
            "secret key with: dotnet user-secrets set \"Stripe:SecretKey\" \"sk_test_...\" " +
            "--project src/Meterly.Web");
}
