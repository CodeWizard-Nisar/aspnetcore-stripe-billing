using Meterly.Core.Integration;
using Meterly.Billing.Webhooks;

namespace Meterly.Tests.Billing;

public sealed class WebhookEventHandlerRegistryTests
{
    [Fact]
    public void A_handler_is_found_by_its_exact_event_type()
    {
        var handler = new FakeWebhookEventHandler("customer.subscription.updated");

        var registry = new WebhookEventHandlerRegistry([handler]);

        Assert.Same(handler, registry.Find("customer.subscription.updated"));
    }

    [Fact]
    public void An_unhandled_event_type_returns_null_rather_than_throwing()
    {
        var registry = new WebhookEventHandlerRegistry([new FakeWebhookEventHandler("invoice.paid")]);

        // Null, because "we do not handle this" is a normal answer. Stripe sends whatever the
        // endpoint is subscribed to, and that list is edited in a dashboard by people. Throwing
        // would turn an unhandled type into a retry, and a retry of something we will never
        // handle is an infinite loop.
        Assert.Null(registry.Find("charge.dispute.created"));
    }

    [Fact]
    public void Lookup_is_case_sensitive()
    {
        var registry = new WebhookEventHandlerRegistry([new FakeWebhookEventHandler("invoice.paid")]);

        // Stripe's event types are lowercase and stable, so an exact match is achievable. A
        // case-insensitive lookup would quietly accept "Invoice.Paid" from a handler whose
        // author typed it from memory — a typo better surfaced than absorbed.
        Assert.Null(registry.Find("Invoice.Paid"));
    }

    [Fact]
    public void Two_handlers_for_one_event_type_is_refused_at_construction()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new WebhookEventHandlerRegistry(
            [
                new FakeWebhookEventHandler("invoice.paid"),
                new FakeWebhookEventHandler("invoice.paid"),
            ]));

        // Refused rather than last-one-wins, which is what a dictionary indexer would silently
        // do. The silent version produces a handler that never runs while its author is certain
        // it is live — nothing fails and no test breaks. The message names the event type so
        // the answer is in the log rather than in a debugger.
        Assert.Contains("invoice.paid", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Exactly one handler", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_registry_is_valid_and_handles_nothing()
    {
        // The state phase 3 ships in: all the machinery, no handlers yet. Every event is
        // recorded as Skipped, which is correct and is why the worker logs a warning about it
        // at startup.
        var registry = new WebhookEventHandlerRegistry([]);

        Assert.Empty(registry.HandledEventTypes);
        Assert.Null(registry.Find("invoice.paid"));
    }

    [Fact]
    public void The_handled_types_are_exposed_for_the_startup_log()
    {
        var registry = new WebhookEventHandlerRegistry(
        [
            new FakeWebhookEventHandler("invoice.paid"),
            new FakeWebhookEventHandler("customer.subscription.deleted"),
        ]);

        Assert.Equal(2, registry.HandledEventTypes.Count);
        Assert.Contains("invoice.paid", registry.HandledEventTypes);
        Assert.Contains("customer.subscription.deleted", registry.HandledEventTypes);
    }

    [Fact]
    public void A_handler_can_own_several_event_types()
    {
        // The invariant is "one handler per event type", not "one event type per handler".
        // customer.subscription.created, .updated and .deleted carry the same object and do
        // the same thing with it; three classes differing by a string constant would be three
        // places for one rule to drift apart.
        var handler = new MultiTypeHandler("customer.subscription.created", "customer.subscription.updated");
        var registry = new WebhookEventHandlerRegistry([handler]);

        Assert.Same(handler, registry.Find("customer.subscription.created"));
        Assert.Same(handler, registry.Find("customer.subscription.updated"));
        Assert.Equal(2, registry.HandledEventTypes.Count);
    }

    [Fact]
    public void Two_handlers_that_overlap_on_one_event_type_are_refused()
    {
        var first = new MultiTypeHandler("invoice.paid", "invoice.payment_failed");
        var second = new MultiTypeHandler("invoice.payment_failed");

        var exception = Assert.Throws<InvalidOperationException>(
            () => new WebhookEventHandlerRegistry([first, second]));

        Assert.Contains("invoice.payment_failed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_handler_that_declares_no_event_types_is_refused()
    {
        // Nothing would ever reach it, and the symptom of that is no symptom at all.
        var exception = Assert.Throws<InvalidOperationException>(
            () => new WebhookEventHandlerRegistry([new MultiTypeHandler()]));

        Assert.Contains("declares no event types", exception.Message, StringComparison.Ordinal);
    }

    private sealed class MultiTypeHandler(params string[] eventTypes) : IWebhookEventHandler
    {
        public IReadOnlyCollection<string> EventTypes { get; } = eventTypes;

        public Task<WebhookHandlerResult> HandleAsync(WebhookEvent inboxEvent, CancellationToken cancellationToken) =>
            Task.FromResult(WebhookHandlerResult.Applied());
    }
}
