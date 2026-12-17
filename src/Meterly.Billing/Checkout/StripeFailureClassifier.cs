using System.Net;
using Stripe;

namespace Meterly.Billing.Checkout;

/// <summary>
/// Decides whether a Stripe failure is worth retrying, and what to write on the row.
/// </summary>
/// <remarks>
/// Public and static so it can be tested directly. The adapter that uses it cannot be
/// tested without a network, but this — the part that actually contains the decisions —
/// can be, by constructing the exceptions Stripe would have thrown.
/// </remarks>
public static class StripeFailureClassifier
{
    public static CheckoutGatewayException Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            StripeException stripe => ClassifyStripe(stripe),

            // The SDK normally wraps connection problems, but a timeout or a socket error
            // can surface raw — particularly through HttpClient handlers. Transient by
            // nature: nothing about the request was rejected, it did not complete.
            HttpRequestException => Transient(
                "Could not reach Stripe (network error).", exception),

            TaskCanceledException or TimeoutException => Transient(
                "The request to Stripe timed out.", exception),

            // Anything else is a bug in our code rather than a provider failure, and
            // dressing it up as a payment problem would hide it. Permanent, so it is loud.
            _ => new CheckoutGatewayException(
                CheckoutFailureKind.Permanent,
                $"Unexpected error creating a Checkout Session: {exception.GetType().Name}.",
                exception),
        };
    }

    private static CheckoutGatewayException ClassifyStripe(StripeException stripe)
    {
        // An api_connection_error means the SDK exhausted MaxNetworkRetries without
        // reaching Stripe, or lost the response. Checked before the status code, because
        // in this case there is no meaningful status to check.
        if (string.Equals(stripe.StripeError?.Type, "api_connection_error", StringComparison.Ordinal))
        {
            return Transient("Could not reach Stripe after retries.", stripe);
        }

        var status = stripe.HttpStatusCode;

        // No status at all: the request never got far enough to receive one.
        if (status == 0)
        {
            return Transient("Stripe did not respond.", stripe);
        }

        if ((int)status >= 500)
        {
            // Stripe's own fault and explicitly retryable. Note the SDK has ALREADY retried
            // twice by the time this is reached, so an immediate third attempt inside this
            // request would be the fourth — hence the customer is told to try again rather
            // than being made to wait longer.
            return Transient($"Stripe returned {(int)status} after retries.", stripe);
        }

        if (status == HttpStatusCode.TooManyRequests)
        {
            // 429 is a 4xx that IS retryable, which is the reason this method exists
            // instead of a `>= 500` check at the call site.
            return Transient("Rate limited by Stripe.", stripe);
        }

        if (status == HttpStatusCode.Conflict)
        {
            // Stripe returns 409 when an idempotency key is reused while the original
            // request is still in flight. Retrying is correct and will return the original
            // response once it settles.
            return Transient("A request with this idempotency key is still in flight.", stripe);
        }

        // Everything else in the 4xx range: Stripe looked at the request and refused it.
        // Repeating it changes nothing.
        //
        // The error CODE is included because it is a short, stable token that says what to
        // fix ("resource_missing" means the price id is wrong; "api_key_expired" means the
        // key is). The error MESSAGE is not, deliberately: Stripe's messages are prose
        // written for developers, can be long, and sometimes echo back request contents.
        // This string is about to be stored on a row linked to a customer, so it carries
        // the diagnosis and not the payload. The full exception goes to the logs.
        var code = stripe.StripeError?.Code ?? stripe.StripeError?.Type ?? "unknown";

        return new CheckoutGatewayException(
            CheckoutFailureKind.Permanent,
            $"Stripe rejected the request ({(int)status}, {code}).",
            stripe);
    }

    private static CheckoutGatewayException Transient(string reason, Exception inner) =>
        new(CheckoutFailureKind.Transient, reason, inner);
}
