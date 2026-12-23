using Meterly.Core.Integration;
using Stripe;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// Turns a stored inbox payload back into a typed Stripe object.
/// </summary>
/// <remarks>
/// WHY THE PAYLOAD IS PARSED HERE AND NOT AT THE ENDPOINT: the endpoint's only job is to not
/// lose the event. It verifies the signature over the raw bytes and reads five envelope
/// fields with System.Text.Json — deliberately not with the SDK's typed model, because
/// coupling "is this authentic" to "does my SDK version understand this payload" means an API
/// version bump loses events at the door, with no row to look at afterwards.
///
/// By the time execution reaches this class the event is durably stored, so a deserialisation
/// failure is cheap: it becomes a failed attempt on a row that still holds the original
/// bytes, retried and then dead-lettered, visible in the admin log and requeueable.
///
/// WHICH MAKES THE RETRIES GENUINELY USEFUL, not just harmless. The most likely reason a
/// payload fails to deserialise is an SDK that predates a field Stripe now sends. That is
/// fixed by deploying a newer Stripe.net — and because the raw bytes were kept, the same
/// event can then be requeued and applied. A design that parsed at the door would have
/// answered 400 and the event would be gone.
///
/// THROWS RATHER THAN RETURNING A RESULT, because every caller is a handler, and handlers
/// signal failure by throwing. A result type here would just be unwrapped and rethrown at
/// every call site, or — worse — forgotten at one of them.
/// </remarks>
public static class StripeEventPayloadReader
{
    /// <summary>Reads <c>data.object</c> as <typeparamref name="T"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// The payload is not parseable, or carries an object of a different type.
    /// </exception>
    public static T Read<T>(WebhookEvent inboxEvent)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(inboxEvent);

        Event stripeEvent;

        try
        {
            // throwOnApiVersionMismatch: false is the important argument. Stripe stamps every
            // event with the API version of the account setting that produced it, which is
            // NOT necessarily the version this SDK was built against — a dashboard upgrade,
            // or an event produced before one, both cause a mismatch. Throwing on it would
            // reject events that deserialise perfectly well, and the mismatch is already
            // recorded: the inbox row keeps api_version for exactly this diagnosis.
            stripeEvent = EventUtility.ParseEvent(inboxEvent.Payload, throwOnApiVersionMismatch: false);
        }
        catch (Exception exception) when (exception is StripeException or Newtonsoft.Json.JsonException)
        {
            throw new InvalidOperationException(
                $"Webhook event {inboxEvent.StripeEventId} ({inboxEvent.EventType}) could not be " +
                $"parsed by this version of Stripe.net. The raw payload is kept on the inbox row; " +
                $"if this is an API version skew, deploy a newer SDK and requeue the row.",
                exception);
        }

        if (stripeEvent.Data?.Object is not T typed)
        {
            // A type mismatch is not a transient fault, but it still goes down the retry path
            // rather than being skipped. Skipping marks the row terminal and "we quietly did
            // not apply this" is the one outcome that must never be the default: a
            // dead-lettered row is visible and requeueable, a skipped one looks handled.
            throw new InvalidOperationException(
                $"Webhook event {inboxEvent.StripeEventId} ({inboxEvent.EventType}) carries " +
                $"data.object of type '{stripeEvent.Data?.Object?.GetType().Name ?? "null"}', but " +
                $"{typeof(T).Name} was expected. The handler is registered for the wrong event type.");
        }

        return typed;
    }
}
