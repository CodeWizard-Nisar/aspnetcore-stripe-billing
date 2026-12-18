using System.Text.Json;
using Meterly.Billing.Configuration;
using Microsoft.Extensions.Logging;
using Stripe;

namespace Meterly.Billing.Webhooks;

/// <summary>
/// Verifies a Stripe-Signature header against the raw body, then reads the event envelope.
/// </summary>
/// <remarks>
/// THE THING TO UNDERSTAND ABOUT WEBHOOK SIGNATURES, because it is not the same as any other
/// authentication in this application.
///
/// A cookie or a bearer token authenticates the CALLER: the server checks a credential and
/// learns who is asking. A webhook signature authenticates the MESSAGE: there is no session,
/// no identity, and no state on our side — just an HMAC-SHA256 over the string
/// "{timestamp}.{body}", keyed with a secret only Stripe and this deployment hold. If the
/// HMAC we compute matches the one in the header, the bytes in front of us are the bytes
/// Stripe sent, unaltered, and nobody without the secret produced them.
///
/// WHY THE TIMESTAMP IS INSIDE THE SIGNED STRING rather than alongside it: without it, a
/// valid (body, signature) pair is valid forever. Anyone who captures one — a proxy log, a
/// screenshot of a webhook debugger, a leaked bug report — can replay it tomorrow and it
/// will verify, because the HMAC of the body has not changed. Signing the timestamp too
/// means the attacker cannot move it without invalidating the signature, so a replay is
/// detectable by age alone. That is what <see cref="StripeOptions.WebhookToleranceSeconds"/>
/// bounds, and it is why widening that window to paper over a wrong server clock is a bad
/// trade: it widens the replay window by the same amount.
///
/// Note also that signature verification is NOT idempotency. A replay of yesterday's event
/// is stopped by the timestamp; a legitimate REDELIVERY of today's event has a fresh
/// timestamp, a valid signature, and must be let through the door — and then stopped by the
/// inbox's unique index, which is step 2. Two different problems, two different mechanisms.
/// Conflating them produces either a system that drops real retries or one that applies
/// replays.
/// </remarks>
public sealed class StripeWebhookSignatureVerifier(
    StripeOptions options,
    TimeProvider timeProvider,
    ILogger<StripeWebhookSignatureVerifier> logger) : IWebhookSignatureVerifier
{
    public WebhookVerificationResult Verify(string payload, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader))
        {
            // Checked before handing anything to the SDK. Not because the SDK would misbehave
            // — it throws on an unparseable header — but because "no header at all" and "a
            // header that does not verify" are different events operationally. The first is
            // almost always a health checker, a scanner, or a developer with curl; the second
            // means somebody is sending us signed-looking traffic, or our secret is wrong.
            // Logging them at the same level makes the interesting one invisible.
            return WebhookVerificationResult.Rejected(
                WebhookVerificationOutcome.MissingSignature,
                "No Stripe-Signature header was present on the request.");
        }

        if (string.IsNullOrWhiteSpace(payload))
        {
            return WebhookVerificationResult.Rejected(
                WebhookVerificationOutcome.MissingSignature,
                "The request body was empty.");
        }

        try
        {
            EventUtility.ValidateSignature(
                payload,
                signatureHeader,
                options.WebhookSigningSecret,
                options.WebhookToleranceSeconds,

                // The clock is injected rather than read from DateTimeOffset.UtcNow inside
                // the SDK's convenience overload. WHY it is worth reaching for the longer
                // overload: the tolerance check is the replay defence, and a defence you
                // cannot move time against is a defence you cannot test. Phase 4's test
                // clock work depends on this, and so does the "an hour-old signature is
                // rejected" test that exists today.
                timeProvider.GetUtcNow().ToUnixTimeSeconds());
        }
        catch (StripeException exception)
        {
            // Logged here, with the exception, at Warning — and deliberately NOT returned to
            // the caller. Stripe.net's message is genuinely good at diagnosing a secret
            // mismatch (it reports the length and last four characters of the secret you
            // supplied against the one the destination expects), which makes it the first
            // thing you want in your own logs and the last thing you want echoed in an HTTP
            // response to an unauthenticated caller who may be probing.
            //
            // Warning rather than Error: a single rejected signature is internet background
            // noise. A sustained run of them is the real signal, and that is a job for an
            // alert on the rate, not for a louder level on each one.
            logger.LogWarning(
                exception,
                "Rejected a webhook delivery: signature verification failed.");

            return WebhookVerificationResult.Rejected(
                WebhookVerificationOutcome.InvalidSignature,
                "The Stripe-Signature header did not verify against the request body.");
        }

        // Past this line the bytes are provably Stripe's. Everything before it was security;
        // everything after it is parsing, and the two are kept apart on purpose.
        return ReadEnvelope(payload);
    }

    /// <summary>
    /// Reads the five fields the inbox row needs, and nothing else.
    /// </summary>
    /// <remarks>
    /// System.Text.Json's DOM rather than the Stripe SDK's typed model — the reasoning is on
    /// <see cref="VerifiedWebhookEnvelope"/> and is the main lesson of this file. In short:
    /// this parse must not be able to fail because of a version skew between Stripe's event
    /// rendering and our SDK, because a failure here loses the event entirely.
    ///
    /// Note what is NOT rejected: an unrecognised <c>object</c> value, an event type we have
    /// never heard of, a <c>data</c> block of any shape. All of those are stored and sorted
    /// out by the processor. The endpoint is not the place to have opinions about content —
    /// an opinion here is expressed as a non-2xx, and a non-2xx is a retry, and a retry of
    /// something we will reject identically is an infinite loop with an email at the end of
    /// it.
    /// </remarks>
    private WebhookVerificationResult ReadEnvelope(string payload)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return Malformed("The payload was valid JSON but not an object.");
            }

            if (!TryReadString(root, "id", out var eventId))
            {
                return Malformed("The payload has no usable 'id'.");
            }

            if (!TryReadString(root, "type", out var eventType))
            {
                return Malformed("The payload has no usable 'type'.");
            }

            if (!root.TryGetProperty("created", out var created)
                || created.ValueKind != JsonValueKind.Number
                || !created.TryGetInt64(out var createdUnixSeconds))
            {
                return Malformed("The payload has no usable 'created' timestamp.");
            }

            // api_version may legitimately be absent or null on some event shapes, so its
            // absence is not an error — but it IS the column you will want when a replay of
            // a six-month-old event fails to deserialise, which is why it is carried at all.
            var apiVersion = TryReadString(root, "api_version", out var version)
                ? version
                : null;

            var isLiveMode =
                root.TryGetProperty("livemode", out var livemode)
                && livemode.ValueKind == JsonValueKind.True;

            return WebhookVerificationResult.Verified(new VerifiedWebhookEnvelope(
                EventId: eventId,
                EventType: eventType,

                // Unix seconds, which is what Stripe's `created` is. Converted here rather
                // than stored as a number so that nothing downstream has to remember the
                // unit — a long called "created" is the kind of field that eventually gets
                // compared against milliseconds.
                EventCreatedAt: DateTimeOffset.FromUnixTimeSeconds(createdUnixSeconds),
                ApiVersion: apiVersion,
                IsLiveMode: isLiveMode));
        }
        catch (JsonException exception)
        {
            // Error, not Warning, and this is the one verification outcome that deserves it.
            // The signature already passed, so this body came from somebody holding the
            // signing secret — which is Stripe, or someone who should not have it. Either
            // way it is not routine and somebody should look at it today.
            logger.LogError(
                exception,
                "A webhook delivery passed signature verification but its body is not valid JSON.");

            return Malformed("The payload is not valid JSON.");
        }
    }

    private static WebhookVerificationResult Malformed(string reason) =>
        WebhookVerificationResult.Rejected(WebhookVerificationOutcome.MalformedPayload, reason);

    private static bool TryReadString(JsonElement root, string name, out string value)
    {
        if (root.TryGetProperty(name, out var property)
            && property.ValueKind == JsonValueKind.String)
        {
            var raw = property.GetString();

            if (!string.IsNullOrWhiteSpace(raw))
            {
                value = raw;
                return true;
            }
        }

        value = string.Empty;
        return false;
    }
}
