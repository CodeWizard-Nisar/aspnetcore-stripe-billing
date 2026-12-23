using Meterly.Core.Checkout;
using Meterly.Core.Integration;

namespace Meterly.Tests.Billing;

/// <summary>
/// The two checkout-session handlers, driven through the inbox.
/// </summary>
public class CheckoutSessionHandlerTests
{
    [Fact]
    public async Task A_completed_session_completes_the_attempt_and_links_the_customer()
    {
        using var harness = new HandlerHarness();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        await EnqueueAsync(harness, "evt_done", "checkout.session.completed", attempt.Id);

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);

        var stored = await harness.GetAttemptAsync(attempt.Id);

        Assert.Equal(CheckoutAttemptStatus.Completed, stored.Status);
        Assert.Equal(harness.Now, stored.CompletedAt);

        // The first moment Meterly learns the provider id. Without it the Customer Portal link
        // and every later lookup by provider id have nothing to work with.
        Assert.Equal("cus_test_1", (await harness.GetCustomerAsync(customer.Id)).StripeCustomerId);
    }

    [Fact]
    public async Task The_completed_handler_does_not_create_the_subscription()
    {
        // The session carries a subscription ID — a string — not the object. Building a row
        // from it would mean guessing status and periods, or making a synchronous API call
        // from inside a webhook handler. customer.subscription.created owns that job.
        using var harness = new HandlerHarness();
        await harness.SeedPlansAsync();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        await EnqueueAsync(harness, "evt_done", "checkout.session.completed", attempt.Id);
        await harness.DrainAsync();

        Assert.Equal(0, await harness.CountSubscriptionsAsync());
    }

    [Fact]
    public async Task A_session_that_completes_an_attempt_we_recorded_as_failed_is_still_honoured()
    {
        // Phase 2 marks an attempt Failed when the call to Stripe throws. A network error on
        // the way BACK means the session may have been created anyway — and the customer may
        // since have paid on it. Stripe's word wins over our local guess; anything else means
        // taking money and recording that nothing happened.
        using var harness = new HandlerHarness();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(
            customer,
            configure: a => a.Fail("timed out calling Stripe", FixedTimeProvider.DefaultNow));

        Assert.Equal(CheckoutAttemptStatus.Failed, attempt.Status);

        await EnqueueAsync(harness, "evt_recovered", "checkout.session.completed", attempt.Id);

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);
        Assert.Equal(CheckoutAttemptStatus.Completed, (await harness.GetAttemptAsync(attempt.Id)).Status);
    }

    [Fact]
    public async Task A_session_for_an_attempt_we_do_not_have_is_skipped_not_retried()
    {
        // Phase 2 commits the attempt BEFORE calling Stripe — the write-ahead pattern — so by
        // the time Stripe can emit an event the row is visible. There is no race for a retry
        // to win, which means a missing attempt has one explanation: it is not ours.
        using var harness = new HandlerHarness();

        await EnqueueAsync(harness, "evt_foreign", "checkout.session.completed", Guid.NewGuid());

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Skipped);
        Assert.Equal(WebhookProcessingStatus.Skipped, (await harness.GetEventAsync("evt_foreign")).Status);
    }

    [Fact]
    public async Task A_one_off_payment_session_is_skipped_by_name()
    {
        using var harness = new HandlerHarness();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        await harness.EnqueueAsync(
            "evt_pack",
            "checkout.session.completed",
            StripePayloads.CheckoutSession(
                "evt_pack",
                "checkout.session.completed",
                "cs_test_1",
                harness.Now,
                attempt.Id.ToString(),
                subscriptionId: null,
                mode: "payment"));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Skipped);

        // Named rather than ignored, so the admin log shows a payment we chose not to apply
        // instead of showing nothing at all. Credit packs arrive in Phase 5.
        var stored = await harness.GetEventAsync("evt_pack");

        Assert.Contains("payment", stored.LastError ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(CheckoutAttemptStatus.Pending, (await harness.GetAttemptAsync(attempt.Id)).Status);
    }

    [Fact]
    public async Task An_expired_session_expires_the_attempt()
    {
        using var harness = new HandlerHarness();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        await harness.EnqueueAsync(
            "evt_expired",
            "checkout.session.expired",
            StripePayloads.CheckoutSession(
                "evt_expired",
                "checkout.session.expired",
                "cs_test_1",
                harness.Now,
                attempt.Id.ToString(),
                customerId: null,
                subscriptionId: null,
                status: "expired",
                paymentStatus: "unpaid"));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);
        Assert.Equal(CheckoutAttemptStatus.Expired, (await harness.GetAttemptAsync(attempt.Id)).Status);
    }

    [Fact]
    public async Task An_expiry_cannot_overwrite_a_completed_attempt()
    {
        // THE HOLE PHASE 2 LEFT OPEN, now closed. MarkExpired has no terminal guard of its
        // own; the guard is at the call site, where it can also produce the right outcome — a
        // Skipped row with a reason, visible in the admin log.
        //
        // The ordering is not hypothetical: the inbox drains by Stripe's `created` timestamp,
        // but a redelivery after a 503 arrives whenever Stripe's retry schedule says so.
        using var harness = new HandlerHarness();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        await EnqueueAsync(harness, "evt_done", "checkout.session.completed", attempt.Id);
        await harness.DrainAsync();

        await harness.EnqueueAsync(
            "evt_late_expiry",
            "checkout.session.expired",
            StripePayloads.CheckoutSession(
                "evt_late_expiry",
                "checkout.session.expired",
                "cs_test_1",
                harness.Now.AddSeconds(60),
                attempt.Id.ToString(),
                status: "expired"),
            harness.Now.AddSeconds(60));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Skipped);

        // Without the guard, every admin screen would now say this checkout never happened.
        Assert.Equal(CheckoutAttemptStatus.Completed, (await harness.GetAttemptAsync(attempt.Id)).Status);
    }

    [Fact]
    public async Task Reprocessing_a_completed_session_changes_nothing()
    {
        using var harness = new HandlerHarness();
        var customer = await harness.SeedCustomerAsync();
        var attempt = await harness.SeedAttemptAsync(customer);

        await EnqueueAsync(harness, "evt_done", "checkout.session.completed", attempt.Id);
        await harness.DrainAsync();

        var first = await harness.GetAttemptAsync(attempt.Id);

        // Advanced so a second MarkCompleted would be visible as a changed timestamp.
        harness.Clock.Now = harness.Now.AddMinutes(5);

        await harness.RequeueAsync("evt_done");
        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Processed);

        var second = await harness.GetAttemptAsync(attempt.Id);

        Assert.Equal(CheckoutAttemptStatus.Completed, second.Status);
        Assert.Equal(first.CompletedAt, second.CompletedAt);
    }

    [Fact]
    public async Task A_session_with_no_client_reference_id_is_skipped()
    {
        using var harness = new HandlerHarness();

        await harness.EnqueueAsync(
            "evt_nolink",
            "checkout.session.completed",
            StripePayloads.CheckoutSession(
                "evt_nolink",
                "checkout.session.completed",
                "cs_test_1",
                harness.Now,
                clientReferenceId: null));

        var summary = await harness.DrainAsync();

        Assert.Equal(1, summary.Skipped);
    }

    private static Task EnqueueAsync(
        HandlerHarness harness,
        string eventId,
        string eventType,
        Guid attemptId) =>
        harness.EnqueueAsync(
            eventId,
            eventType,
            StripePayloads.CheckoutSession(
                eventId,
                eventType,
                "cs_test_1",
                harness.Now,
                attemptId.ToString()));
}
