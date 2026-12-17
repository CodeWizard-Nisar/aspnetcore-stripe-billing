using System.Net;
using System.Text;
using Meterly.Billing.Checkout;
using Meterly.Core.Checkout;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Meterly.Tests.Web;

/// <summary>
/// Step 5: what the customer sees, and what the row says, when Stripe fails.
/// </summary>
public class CheckoutFailureTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StringContent Body() =>
        new("""{"planKey":"pro-monthly"}""", Encoding.UTF8, "application/json");

    private static async Task<CheckoutAttempt> SingleAttemptAsync(MeterlyWebFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        return await db.CheckoutAttempts.AsNoTracking().SingleAsync(Ct);
    }

    [Fact]
    public async Task A_transient_failure_is_503_and_tells_the_customer_to_try_again()
    {
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(
            CheckoutFailureKind.Transient, "Stripe returned 503 after retries.");

        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Body(), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        var payload = await response.Content.ReadAsStringAsync(Ct);
        Assert.Contains("Payments are busy", payload, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_transient_failure_sets_retry_after()
    {
        // 503 without Retry-After leaves every client to invent its own backoff.
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(
            CheckoutFailureKind.Transient, "Could not reach Stripe.");

        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Body(), Ct);

        Assert.NotNull(response.Headers.RetryAfter);
    }

    [Fact]
    public async Task A_permanent_failure_is_500_and_does_not_promise_a_retry()
    {
        // Retrying cannot help, so saying "try again" would be a lie, and a 500 is what
        // pages somebody — which is correct, because this is our bug.
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(
            CheckoutFailureKind.Permanent, "Stripe rejected the request (404, resource_missing).");

        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Body(), Ct);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Null(response.Headers.RetryAfter);

        var payload = await response.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain("try again", payload, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_permanent_failure_gives_the_customer_a_reference_they_can_quote()
    {
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(
            CheckoutFailureKind.Permanent, "Stripe rejected the request (400, parameter_invalid).");

        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Body(), Ct);
        var payload = await response.Content.ReadAsStringAsync(Ct);
        var attempt = await SingleAttemptAsync(factory);

        Assert.Contains(attempt.Id.ToString(), payload, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CheckoutFailureKind.Transient)]
    [InlineData(CheckoutFailureKind.Permanent)]
    public async Task Either_kind_of_failure_is_recorded_on_the_attempt(CheckoutFailureKind kind)
    {
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(kind, "It went wrong.");

        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body(), Ct);

        var attempt = await SingleAttemptAsync(factory);

        Assert.Equal(CheckoutAttemptStatus.Failed, attempt.Status);
        Assert.Equal("It went wrong.", attempt.FailureReason);
        Assert.NotNull(attempt.FailedAt);
    }

    [Fact]
    public async Task A_failed_attempt_keeps_a_null_session_id_so_reconciliation_can_find_it()
    {
        // The signal that matters. A transient failure means we do not KNOW whether Stripe
        // created a session — the row says only that we never saw one. Failed plus a null
        // session id plus a stored idempotency key is exactly what Phase 5 needs to go and
        // ask Stripe whether a session for that key exists.
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(
            CheckoutFailureKind.Transient, "Stripe did not respond.");

        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body(), Ct);

        var attempt = await SingleAttemptAsync(factory);

        Assert.Null(attempt.StripeCheckoutSessionId);
        Assert.Null(attempt.SessionCreatedAt);
        Assert.Equal($"checkout:{attempt.Id}", attempt.IdempotencyKey);
    }

    [Fact]
    public async Task Retrying_after_a_failure_creates_a_new_attempt_with_a_new_key()
    {
        // Consequence of the above, and the reason the first attempt's possible session is
        // allowed to expire rather than being reused: the retry is a new intent with a new
        // key, so Stripe creates a fresh session instead of replaying a stale one.
        using var factory = new MeterlyWebFactory();
        factory.Gateway.ThrowOnCreate = new CheckoutGatewayException(
            CheckoutFailureKind.Transient, "Stripe did not respond.");

        using var client = await factory.CreateSignedInClientAsync();
        await client.PostAsync("/billing/checkout", Body(), Ct);

        factory.Gateway.ThrowOnCreate = null;
        var second = await client.PostAsync("/billing/checkout", Body(), Ct);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();
        var attempts = await db.CheckoutAttempts.AsNoTracking().ToListAsync(Ct);

        Assert.Equal(2, attempts.Count);
        Assert.Single(attempts, a => a.Status == CheckoutAttemptStatus.Failed);
        Assert.Single(attempts, a => a.Status == CheckoutAttemptStatus.SessionCreated);

        // Two attempts, two keys. Stripe treats them as unrelated requests, which is why
        // the second one gets a real session rather than the first one's replayed failure.
        Assert.Equal(2, factory.Gateway.Requests.Select(r => r.IdempotencyKey).Distinct().Count());
    }
}
