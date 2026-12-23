namespace Meterly.Billing.Webhooks;

/// <summary>
/// Maps a Stripe event type to the one handler responsible for it.
/// </summary>
/// <remarks>
/// WHY A REGISTRY RATHER THAN A SWITCH STATEMENT in the processor: a switch puts every
/// handler's dependencies into the processor's constructor, so the processor ends up
/// depending on everything the system can do, and every new event type edits the one file
/// that must not break. Resolving handlers from the container keeps each one's dependencies
/// its own problem.
///
/// WHY IT THROWS ON A DUPLICATE rather than taking the last registration, which is what a
/// dictionary indexer would silently do: two handlers for one event type is always a mistake,
/// and it is the kind that produces a handler which simply never runs. Nothing fails, no test
/// breaks, and one of the two authors is certain their code is live. The exception names both
/// types so the answer is in the message rather than in a debugger.
///
/// The failure happens on first resolve, which in the worker is at startup — before any event
/// is drained, not in the middle of draining one.
/// </remarks>
public sealed class WebhookEventHandlerRegistry
{
    private readonly Dictionary<string, IWebhookEventHandler> _handlers;

    public WebhookEventHandlerRegistry(IEnumerable<IWebhookEventHandler> handlers)
    {
        ArgumentNullException.ThrowIfNull(handlers);

        // Ordinal, case-sensitive. Stripe's event types are lowercase and stable, so an
        // exact match is achievable — and a case-insensitive lookup would quietly accept
        // "Invoice.Paid" from a handler whose author typed it from memory, which is a typo
        // worth surfacing rather than absorbing.
        _handlers = new Dictionary<string, IWebhookEventHandler>(StringComparer.Ordinal);

        foreach (var handler in handlers)
        {
            if (handler.EventTypes.Count == 0)
            {
                // A handler that claims nothing is never reached. Registering one is always a
                // mistake, and it is one that produces no symptom at all — so it is refused
                // here rather than discovered later by an event that was silently skipped.
                throw new InvalidOperationException(
                    $"{handler.GetType().Name} declares no event types, so nothing would ever " +
                    "reach it.");
            }

            foreach (var eventType in handler.EventTypes)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(eventType);

                if (!_handlers.TryAdd(eventType, handler))
                {
                    throw new InvalidOperationException(
                        $"Two webhook handlers are registered for '{eventType}': " +
                        $"{_handlers[eventType].GetType().Name} and " +
                        $"{handler.GetType().Name}. Exactly one handler may own an event type — " +
                        "see the remarks on IWebhookEventHandler for why. Merge them into one " +
                        "handler, or give them distinct event types.");
                }
            }
        }
    }

    /// <summary>The handler for this event type, or null if nothing handles it.</summary>
    /// <remarks>
    /// Null rather than an exception, because "we do not handle this event type" is a normal,
    /// expected answer. Stripe sends whatever the endpoint is subscribed to, subscriptions
    /// are edited in a dashboard by people, and new event types appear in the API over time.
    /// An unhandled type is recorded as Skipped and acknowledged — throwing would make it a
    /// retry, and a retry of something we will never handle is an infinite loop.
    /// </remarks>
    public IWebhookEventHandler? Find(string eventType) =>
        _handlers.GetValueOrDefault(eventType);

    /// <summary>Logged at startup, so the worker's log states what it can actually apply.</summary>
    public IReadOnlyCollection<string> HandledEventTypes => _handlers.Keys;
}
