using System.Net;
using Meterly.Billing.Checkout;
using Stripe;

namespace Meterly.Tests.Billing;

/// <summary>
/// The retry decision, tested without a network.
/// </summary>
/// <remarks>
/// This is the payoff from putting the classification in a static method rather than
/// inline in a catch block. "Does a 429 get retried" is a question with a correct answer
/// and no good way to provoke it from the real Stripe on demand.
/// </remarks>
public class StripeFailureClassifierTests
{
    private static StripeException StripeStatus(HttpStatusCode status, string code) =>
        new(status, new StripeError { Code = code, Type = "invalid_request_error" }, "boom");

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public void A_5xx_from_stripe_is_transient(HttpStatusCode status)
    {
        var failure = StripeFailureClassifier.Classify(StripeStatus(status, "api_error"));

        Assert.Equal(CheckoutFailureKind.Transient, failure.Kind);
        Assert.True(failure.IsTransient);
    }

    [Fact]
    public void A_429_is_transient_even_though_it_is_a_4xx()
    {
        // The case that makes a `>= 500` check at the call site wrong.
        var failure = StripeFailureClassifier.Classify(
            StripeStatus(HttpStatusCode.TooManyRequests, "rate_limit"));

        Assert.Equal(CheckoutFailureKind.Transient, failure.Kind);
    }

    [Fact]
    public void A_409_is_transient_because_the_original_request_is_still_in_flight()
    {
        var failure = StripeFailureClassifier.Classify(
            StripeStatus(HttpStatusCode.Conflict, "idempotency_key_in_use"));

        Assert.Equal(CheckoutFailureKind.Transient, failure.Kind);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "parameter_invalid_empty")]
    [InlineData(HttpStatusCode.Unauthorized, "api_key_expired")]
    [InlineData(HttpStatusCode.Forbidden, "permission_denied")]
    [InlineData(HttpStatusCode.NotFound, "resource_missing")]
    public void A_4xx_rejection_is_permanent(HttpStatusCode status, string code)
    {
        var failure = StripeFailureClassifier.Classify(StripeStatus(status, code));

        Assert.Equal(CheckoutFailureKind.Permanent, failure.Kind);
        Assert.False(failure.IsTransient);
    }

    [Fact]
    public void A_permanent_failure_names_the_status_and_the_error_code()
    {
        // The code is a short stable token that says what to fix. It belongs on the row.
        var failure = StripeFailureClassifier.Classify(
            StripeStatus(HttpStatusCode.NotFound, "resource_missing"));

        Assert.Contains("404", failure.Reason, StringComparison.Ordinal);
        Assert.Contains("resource_missing", failure.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_permanent_failure_does_not_quote_stripes_prose_message()
    {
        // Stripe's messages are written for developers, can be long, and sometimes echo
        // request contents back. This string gets persisted on a customer-linked row, so
        // it carries the diagnosis and not the payload; the logs keep the full exception.
        var stripe = new StripeException(
            HttpStatusCode.BadRequest,
            new StripeError { Code = "parameter_invalid", Type = "invalid_request_error" },
            "No such price: 'price_secret_internal_thing'; a similar object exists in test mode");

        var failure = StripeFailureClassifier.Classify(stripe);

        Assert.DoesNotContain("price_secret_internal_thing", failure.Reason, StringComparison.Ordinal);
        Assert.Same(stripe, failure.InnerException);
    }

    [Fact]
    public void An_api_connection_error_is_transient_whatever_status_it_carries()
    {
        var stripe = new StripeException(
            default,
            new StripeError { Type = "api_connection_error" },
            "An error occurred with our connection to Stripe.");

        var failure = StripeFailureClassifier.Classify(stripe);

        Assert.Equal(CheckoutFailureKind.Transient, failure.Kind);
    }

    [Fact]
    public void A_raw_network_error_is_transient()
    {
        Assert.Equal(
            CheckoutFailureKind.Transient,
            StripeFailureClassifier.Classify(new HttpRequestException("socket closed")).Kind);

        Assert.Equal(
            CheckoutFailureKind.Transient,
            StripeFailureClassifier.Classify(new TaskCanceledException("timed out")).Kind);
    }

    [Fact]
    public void An_unexpected_exception_is_permanent_so_that_it_stays_loud()
    {
        // A NullReferenceException is our bug. Treating it as transient would hide it
        // behind a "please try again" and let it recur forever.
        var failure = StripeFailureClassifier.Classify(new NullReferenceException());

        Assert.Equal(CheckoutFailureKind.Permanent, failure.Kind);
        Assert.Contains(nameof(NullReferenceException), failure.Reason, StringComparison.Ordinal);
    }
}
