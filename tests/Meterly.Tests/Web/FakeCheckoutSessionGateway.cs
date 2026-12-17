using Meterly.Billing.Checkout;

namespace Meterly.Tests.Web;

/// <summary>
/// Stands in for Stripe in the endpoint tests, and records what it was asked for.
/// </summary>
/// <remarks>
/// WHY a hand-written fake rather than a mocking library: what these tests need to assert
/// is the CONTENT of the request — that the idempotency key came off the row, that the
/// price id came from the catalogue, that the customer came from the cookie. A fake that
/// simply keeps the last request makes those assertions read as plain equality checks
/// instead of argument-matcher expressions.
///
/// It can also be told to throw, which is what step 5's failure handling will be tested
/// against: the whole point of that step is behaviour we cannot provoke on demand from
/// the real Stripe.
/// </remarks>
public sealed class FakeCheckoutSessionGateway : ICheckoutSessionGateway
{
    private int _created;

    public CheckoutSessionRequest? LastRequest { get; private set; }

    public List<CheckoutSessionRequest> Requests { get; } = [];

    /// <summary>Set to make the next call throw, simulating a Stripe failure.</summary>
    public Exception? ThrowOnCreate { get; set; }

    /// <summary>
    /// Runs at the moment Stripe would be called, before any result is returned.
    /// </summary>
    /// <remarks>
    /// This is how the write-ahead ordering gets tested rather than assumed. Asserting
    /// "the row exists afterwards" cannot distinguish a row written before the call from
    /// one written after it, and the entire design rests on that distinction. A hook here
    /// lets a test go and look at the database at the one instant where the answer differs.
    /// </remarks>
    public Func<CheckoutSessionRequest, Task>? OnCreate { get; set; }

    /// <summary>
    /// Returns the same session id for repeated idempotency keys, as Stripe does.
    /// </summary>
    public bool ReplayByIdempotencyKey { get; set; }

    public async Task<CheckoutSessionResult> CreateAsync(
        CheckoutSessionRequest request,
        CancellationToken cancellationToken)
    {
        LastRequest = request;
        Requests.Add(request);

        if (OnCreate is { } hook)
        {
            await hook(request);
        }

        if (ThrowOnCreate is { } failure)
        {
            throw failure;
        }

        var sessionId = ReplayByIdempotencyKey
            ? $"cs_test_{request.IdempotencyKey.GetHashCode(StringComparison.Ordinal):x8}"
            : $"cs_test_{Interlocked.Increment(ref _created):D6}";

        return new CheckoutSessionResult(sessionId, $"https://checkout.stripe.test/{sessionId}");
    }
}
