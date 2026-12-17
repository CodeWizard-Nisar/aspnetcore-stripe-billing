using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Meterly.Core.Checkout;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Meterly.Tests.Web;

/// <summary>
/// Step 3: the intent row is written before Stripe would ever be called.
/// </summary>
/// <remarks>
/// These tests are about a side effect rather than a response body, which is the point.
/// The response could be correct while the row was never written, and nothing a caller
/// can see would differ — until the day a response is lost and there is no record to
/// reconcile against. The only way to test a write-ahead record is to go and look at it.
/// </remarks>
public class CheckoutAttemptPersistenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static StringContent Body(string json) =>
        new(json, Encoding.UTF8, "application/json");

    private static async Task<List<CheckoutAttempt>> AttemptsAsync(MeterlyWebFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        return await db.CheckoutAttempts.AsNoTracking().ToListAsync(Ct);
    }

    [Fact]
    public async Task A_successful_checkout_records_the_session_on_the_attempt()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync(
            "/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var attempt = Assert.Single(await AttemptsAsync(factory));

        Assert.Equal(CheckoutAttemptStatus.SessionCreated, attempt.Status);
        Assert.Equal(factory.Gateway.LastRequest!.IdempotencyKey, attempt.IdempotencyKey);
        Assert.NotNull(attempt.StripeCheckoutSessionId);
        Assert.NotNull(attempt.SessionCreatedAt);
        Assert.Equal("pro-monthly", attempt.PlanKey);
    }

    [Fact]
    public async Task The_attempt_is_committed_as_pending_BEFORE_stripe_is_called()
    {
        // The test this whole step exists for. "The row is there afterwards" cannot tell a
        // row written before the call from one written after it, and that distinction is
        // the entire design: only a row that was already committed survives the process
        // dying mid-call. So go and look at the database at the one instant where the two
        // designs differ — while the call is in flight.
        using var factory = new MeterlyWebFactory();

        CheckoutAttempt? observedDuringCall = null;

        factory.Gateway.OnCreate = async _ =>
        {
            // A fresh scope, so this reads committed state rather than the endpoint's
            // change tracker. A row visible here was genuinely written to the database.
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

            observedDuringCall = await db.CheckoutAttempts.AsNoTracking().SingleOrDefaultAsync(Ct);
        };

        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        Assert.NotNull(observedDuringCall);

        // Pending with no session id: the honest state at that moment. A row claiming
        // SessionCreated before Stripe answered would be a lie reconciliation acts on.
        Assert.Equal(CheckoutAttemptStatus.Pending, observedDuringCall!.Status);
        Assert.Null(observedDuringCall.StripeCheckoutSessionId);
    }

    [Fact]
    public async Task The_idempotency_key_sent_to_stripe_is_the_one_derived_from_the_row()
    {
        // Not a key invented at call time. This is what makes the SDK's network retries
        // safe rather than a way to create two sessions.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        var attempt = Assert.Single(await AttemptsAsync(factory));
        var sent = Assert.Single(factory.Gateway.Requests);

        Assert.Equal($"checkout:{attempt.Id}", sent.IdempotencyKey);
    }

    [Fact]
    public async Task Stripe_is_sent_the_server_side_price_and_the_cookie_customer()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync(
            "/billing/checkout",
            Body("""{"planKey":"pro-monthly","priceId":"price_attacker_chosen"}"""),
            Ct);

        var sent = Assert.Single(factory.Gateway.Requests);

        Assert.Equal("price_pro_monthly_test", sent.PriceId);
        Assert.Equal("tester@example.com", sent.CustomerEmail);
        Assert.Equal(14, sent.TrialDays);
    }

    [Fact]
    public async Task The_return_urls_are_absolute_and_carry_the_session_placeholder()
    {
        // Stripe requires absolute URLs, and substitutes {CHECKOUT_SESSION_ID} literally —
        // URL-encoding the braces silently breaks the substitution.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        var sent = Assert.Single(factory.Gateway.Requests);

        Assert.StartsWith("http", sent.SuccessUrl, StringComparison.Ordinal);
        Assert.Contains("{CHECKOUT_SESSION_ID}", sent.SuccessUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("%7B", sent.SuccessUrl, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("{CHECKOUT_SESSION_ID}", sent.CancelUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deployment_with_no_stripe_key_returns_503_and_writes_nothing()
    {
        // The clone-and-run path: someone reading this repository has no Stripe account
        // yet. The app must start, the pricing page must render, and checkout must explain
        // itself rather than throw. 503 for the same reason a missing price id is 503 —
        // the plan is real and this deployment cannot sell it.
        using var factory = new MeterlyWebFactory(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "",
        });

        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync(
            "/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        // Guarded before the row is written: no value in recording an intent we cannot act
        // on, and no value in asking Stripe either.
        Assert.Empty(await AttemptsAsync(factory));
        Assert.Empty(factory.Gateway.Requests);
    }

    [Fact]
    public async Task No_session_is_requested_when_the_plan_is_rejected()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body("""{"planKey":"not-a-plan"}"""), Ct);

        Assert.Empty(factory.Gateway.Requests);
    }

    [Fact]
    public async Task The_attempt_belongs_to_the_signed_in_customer_not_the_body()
    {
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        // Same attack as step 2, now aimed at what gets persisted rather than what gets
        // returned. A row attributed to the wrong customer is worse than a wrong response:
        // the response is forgotten, the row is what someone reads during a dispute.
        await client.PostAsync(
            "/billing/checkout",
            Body($$"""{"planKey":"pro-monthly","customerId":"{{Guid.CreateVersion7()}}"}"""),
            Ct);

        var attempt = Assert.Single(await AttemptsAsync(factory));

        Assert.Equal(factory.SeededCustomerId, attempt.CustomerId);
    }

    [Fact]
    public async Task The_price_id_is_snapshotted_onto_the_attempt()
    {
        // The configured price for pro-monthly in the test factory. Snapshotting it means
        // a webhook arriving later can be matched against what we sent, not against what
        // the configuration says at the time the webhook is processed.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        var attempt = Assert.Single(await AttemptsAsync(factory));

        Assert.False(string.IsNullOrWhiteSpace(attempt.StripePriceId));
        Assert.StartsWith("price_", attempt.StripePriceId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_response_returns_the_attempt_id_that_was_persisted()
    {
        // The id a customer can quote in a support ticket has to be the id we can look up.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync(
            "/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        var payload = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var returnedId = payload.GetProperty("attemptId").GetGuid();

        var attempt = Assert.Single(await AttemptsAsync(factory));

        Assert.Equal(attempt.Id, returnedId);
    }

    [Theory]
    [InlineData("""{"planKey":"not-a-plan"}""")]
    [InlineData("""{"planKey":"free-none"}""")]
    [InlineData("""{"planKey":"pro-yearly"}""")]
    [InlineData("""{"planKey":"price_1AbcDefGhiJklMno"}""")]
    public async Task A_rejected_checkout_writes_no_attempt_at_all(string body)
    {
        // WHY rejected requests are logged but not stored: an unknown plan key never
        // reaches Stripe, so there is no lost-response window to protect against — the
        // entire justification for the row is absent. Storing them would mean anyone with
        // a session could add rows to a billing table by posting nonsense in a loop, and
        // the table whose job is "attempts that might have charged someone" would fill
        // with attempts that provably could not have.
        //
        // Note pro-yearly is in here: a 503 is OUR fault, and it still writes nothing,
        // because nothing was sent.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        var response = await client.PostAsync("/billing/checkout", Body(body), Ct);

        Assert.True(
            response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.ServiceUnavailable,
            $"expected 400 or 503, got {(int)response.StatusCode}.");

        Assert.Empty(await AttemptsAsync(factory));
    }

    [Fact]
    public async Task An_anonymous_caller_writes_no_attempt()
    {
        using var factory = new MeterlyWebFactory();
        await factory.SeedAsync();
        using var client = factory.CreateClient();

        var response = await client.PostAsync(
            "/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await AttemptsAsync(factory));
    }

    [Fact]
    public async Task Clicking_buy_twice_writes_two_attempts_with_two_idempotency_keys()
    {
        // This is deliberately NOT deduplicated, and the reason is worth being explicit
        // about: two clicks are two intents, and we cannot tell an impatient double-click
        // from someone genuinely retrying after a failure. Collapsing them here would mean
        // the second click silently reuses the first attempt's idempotency key, and Stripe
        // would hand back the FIRST session — which is correct for a double-click and wrong
        // for a customer who changed their mind about the plan in between.
        //
        // Step 4 is where this gets interesting: the idempotency key is per attempt, so two
        // attempts create two sessions, and only one of them can ever be completed. The
        // other expires, which is exactly what Expired exists to record.
        using var factory = new MeterlyWebFactory();
        using var client = await factory.CreateSignedInClientAsync();

        await client.PostAsync("/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);
        await client.PostAsync("/billing/checkout", Body("""{"planKey":"pro-monthly"}"""), Ct);

        var attempts = await AttemptsAsync(factory);

        Assert.Equal(2, attempts.Count);
        Assert.Equal(2, attempts.Select(a => a.IdempotencyKey).Distinct().Count());
    }
}
