using Meterly.Billing.Configuration;
using Meterly.Billing.Webhooks;
using Microsoft.Extensions.Logging.Abstractions;
using Stripe;

namespace Meterly.Tests.Billing;

/// <summary>
/// Tests for the thing that stands between the internet and the most privileged code path in
/// the application.
/// </summary>
/// <remarks>
/// WHY THESE SIGN PAYLOADS FOR REAL rather than stubbing the verifier out: a stub would assert
/// that our plumbing calls a method, which is not the question. The question is whether a body
/// that Stripe would actually sign is accepted and whether everything else is refused, and the
/// only honest way to ask it is to compute a genuine HMAC with a genuine secret.
/// EventUtility.GenerateSignatureHeader exists for exactly this and produces the same
/// "t=...,v1=..." header Stripe sends, so these tests exercise the real comparison rather than
/// a model of it.
/// </remarks>
public sealed class StripeWebhookSignatureVerifierTests
{
    private const string Secret = "whsec_meterly_signature_tests_only";

    private static readonly DateTimeOffset Now = FixedTimeProvider.DefaultNow;

    /// <summary>A realistic envelope. Only the five fields the inbox reads actually matter.</summary>
    private static string SamplePayload(
        string id = "evt_1QxTestEvent",
        string type = "customer.subscription.updated",
        long? created = null,
        string? apiVersion = "2025-11-17.clover",
        bool liveMode = false)
    {
        // Built outside the literal: a JSON null and a quoted string are different tokens, and
        // working that out inside an interpolation hole makes the template unreadable.
        var apiVersionToken = apiVersion is null ? "null" : "\"" + apiVersion + "\"";

        return $$"""
        {
          "id": "{{id}}",
          "object": "event",
          "api_version": {{apiVersionToken}},
          "created": {{created ?? Now.ToUnixTimeSeconds()}},
          "livemode": {{(liveMode ? "true" : "false")}},
          "type": "{{type}}",
          "data": { "object": { "id": "sub_1QxTest", "object": "subscription" } }
        }
        """;
    }

    private static StripeWebhookSignatureVerifier CreateVerifier(
        DateTimeOffset? now = null,
        long toleranceSeconds = 300,
        string secret = Secret) =>
        new(
            new StripeOptions
            {
                SecretKey = "sk_test_meterly_tests_only",
                PublishableKey = "pk_test_meterly_tests_only",
                WebhookSigningSecret = secret,
                WebhookToleranceSeconds = toleranceSeconds,
            },
            new FixedTimeProvider(now ?? Now),
            NullLogger<StripeWebhookSignatureVerifier>.Instance);

    private static string Sign(string payload, DateTimeOffset? at = null, string secret = Secret) =>
        EventUtility.GenerateSignatureHeader(payload, secret, (at ?? Now).ToUnixTimeSeconds());

    [Fact]
    public void A_payload_signed_with_the_configured_secret_is_verified()
    {
        var payload = SamplePayload();

        var result = CreateVerifier().Verify(payload, Sign(payload));

        Assert.Equal(WebhookVerificationOutcome.Verified, result.Outcome);
        Assert.True(result.IsVerified);
    }

    [Fact]
    public void The_envelope_carries_the_five_fields_the_inbox_needs()
    {
        var created = Now.AddMinutes(-2);

        var payload = SamplePayload(
            id: "evt_1QxEnvelope",
            type: "invoice.paid",
            created: created.ToUnixTimeSeconds(),
            apiVersion: "2025-11-17.clover");

        var result = CreateVerifier().Verify(payload, Sign(payload));

        var envelope = result.Envelope;

        Assert.NotNull(envelope);
        Assert.Equal("evt_1QxEnvelope", envelope.EventId);
        Assert.Equal("invoice.paid", envelope.EventType);

        // Unix seconds in, DateTimeOffset out. Asserted because a unit mix-up here puts every
        // event in 1970 or in the year 56000, and the out-of-order defence in step 4 compares
        // against exactly this value.
        Assert.Equal(created, envelope.EventCreatedAt);
        Assert.Equal("2025-11-17.clover", envelope.ApiVersion);
        Assert.False(envelope.IsLiveMode);
    }

    [Fact]
    public void A_payload_signed_with_a_different_secret_is_rejected()
    {
        var payload = SamplePayload();

        // The forgery that matters: a well-formed header, correct timestamp, valid HMAC —
        // computed with a secret we do not share. This is what an attacker who has read the
        // Stripe documentation sends.
        var header = Sign(payload, secret: "whsec_an_attackers_own_secret");

        var result = CreateVerifier().Verify(payload, header);

        Assert.Equal(WebhookVerificationOutcome.InvalidSignature, result.Outcome);
        Assert.Null(result.Envelope);
    }

    [Fact]
    public void A_body_altered_after_signing_is_rejected_even_when_the_change_is_cosmetic()
    {
        var payload = SamplePayload();
        var header = Sign(payload);

        // ONE SPACE. Semantically identical JSON, same keys, same values — and the signature
        // no longer verifies, because the HMAC covers bytes and not meaning.
        //
        // This test is the reason the endpoint reads the raw stream instead of binding a
        // parameter. Deserialising and re-serialising is a much bigger change than this one
        // space: key order, whitespace, number formatting all move. If a space breaks it, a
        // round-trip through System.Text.Json never had a chance.
        var tampered = payload.Replace("\"id\":", "\"id\" :", StringComparison.Ordinal);

        Assert.NotEqual(payload, tampered);

        var result = CreateVerifier().Verify(tampered, header);

        Assert.Equal(WebhookVerificationOutcome.InvalidSignature, result.Outcome);
    }

    [Fact]
    public void A_signature_just_inside_the_tolerance_is_accepted()
    {
        var payload = SamplePayload();
        var header = Sign(payload, at: Now.AddSeconds(-299));

        var result = CreateVerifier(toleranceSeconds: 300).Verify(payload, header);

        Assert.Equal(WebhookVerificationOutcome.Verified, result.Outcome);
    }

    [Fact]
    public void A_signature_older_than_the_tolerance_is_rejected()
    {
        var payload = SamplePayload();
        var header = Sign(payload, at: Now.AddSeconds(-301));

        var result = CreateVerifier(toleranceSeconds: 300).Verify(payload, header);

        // The replay defence, and the only reason the timestamp is inside the signed string.
        // Note the HMAC here is perfectly valid: this body really was signed with the real
        // secret. It is refused on age alone.
        Assert.Equal(WebhookVerificationOutcome.InvalidSignature, result.Outcome);
    }

    [Fact]
    public void A_signature_dated_in_the_future_beyond_the_tolerance_is_also_rejected()
    {
        var payload = SamplePayload();
        var header = Sign(payload, at: Now.AddSeconds(600));

        var result = CreateVerifier(toleranceSeconds: 300).Verify(payload, header);

        // Asserted because the check is on absolute difference, not on "older than". A
        // one-sided check would let an attacker buy unlimited replay time by post-dating the
        // timestamp — the signature covers it, but the signature is theirs to compute once
        // they hold the secret, and the point of the window is to bound the damage when they
        // only hold a captured copy.
        Assert.Equal(WebhookVerificationOutcome.InvalidSignature, result.Outcome);
    }

    [Fact]
    public void A_missing_header_is_reported_differently_from_a_wrong_one()
    {
        var payload = SamplePayload();

        var missing = CreateVerifier().Verify(payload, signatureHeader: null);
        var blank = CreateVerifier().Verify(payload, signatureHeader: "   ");
        var wrong = CreateVerifier().Verify(payload, Sign(payload, secret: "whsec_wrong"));

        // Same HTTP status, different outcome, on purpose. "No header" is a scanner or a
        // health check; "wrong header" is somebody sending signed-looking traffic or a secret
        // that has been rotated out from under us. Only the second is worth an alert, and
        // that distinction has to survive as far as the logs.
        Assert.Equal(WebhookVerificationOutcome.MissingSignature, missing.Outcome);
        Assert.Equal(WebhookVerificationOutcome.MissingSignature, blank.Outcome);
        Assert.Equal(WebhookVerificationOutcome.InvalidSignature, wrong.Outcome);
    }

    [Fact]
    public void An_empty_body_is_rejected_without_reaching_the_signature_check()
    {
        var result = CreateVerifier().Verify(string.Empty, Sign(string.Empty));

        Assert.Equal(WebhookVerificationOutcome.MissingSignature, result.Outcome);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("[1, 2, 3]")]
    [InlineData("\"a bare string\"")]
    public void A_signed_body_that_is_not_an_event_object_is_malformed_not_invalid(string payload)
    {
        var result = CreateVerifier().Verify(payload, Sign(payload));

        // MalformedPayload, not InvalidSignature. The signature passed — this body genuinely
        // came from someone holding the secret — so conflating the two would hide a real
        // integrity problem inside the noise of internet probes.
        Assert.Equal(WebhookVerificationOutcome.MalformedPayload, result.Outcome);
    }

    [Theory]
    [InlineData("""{ "object": "event", "type": "invoice.paid", "created": 1773480000 }""")]
    [InlineData("""{ "id": "evt_1", "created": 1773480000 }""")]
    [InlineData("""{ "id": "evt_1", "type": "invoice.paid" }""")]
    [InlineData("""{ "id": "", "type": "invoice.paid", "created": 1773480000 }""")]
    [InlineData("""{ "id": "evt_1", "type": "invoice.paid", "created": "not a number" }""")]
    public void An_envelope_missing_a_field_the_inbox_needs_is_malformed(string payload)
    {
        var result = CreateVerifier().Verify(payload, Sign(payload));

        Assert.Equal(WebhookVerificationOutcome.MalformedPayload, result.Outcome);
    }

    [Fact]
    public void An_unknown_event_type_is_still_verified()
    {
        // The endpoint has no opinion about content. An event type this build has never heard
        // of is accepted, stored, and skipped by the processor — because the alternative is a
        // non-2xx, and a non-2xx is a retry, and a retry of something we will refuse
        // identically is an infinite loop ending in a disabled endpoint.
        var payload = SamplePayload(type: "some.event.invented.next.year");

        var result = CreateVerifier().Verify(payload, Sign(payload));

        Assert.Equal(WebhookVerificationOutcome.Verified, result.Outcome);
        Assert.Equal("some.event.invented.next.year", result.Envelope!.EventType);
    }

    [Fact]
    public void An_absent_api_version_reads_as_null_rather_than_empty()
    {
        var payload = SamplePayload(apiVersion: null);

        var result = CreateVerifier().Verify(payload, Sign(payload));

        // Null, not "". The column is nullable and an empty string would make
        // "no version was sent" indistinguishable from "a version was sent and lost".
        Assert.Equal(WebhookVerificationOutcome.Verified, result.Outcome);
        Assert.Null(result.Envelope!.ApiVersion);
    }

    [Fact]
    public void A_live_mode_event_is_verified_and_flagged_rather_than_refused()
    {
        var payload = SamplePayload(liveMode: true);

        var result = CreateVerifier().Verify(payload, Sign(payload));

        // Verified, deliberately. A live event arriving here is an incident, but refusing it
        // would bury the incident in Stripe's retry queue where nobody looks. It is accepted,
        // flagged, and refused by the processor instead.
        Assert.Equal(WebhookVerificationOutcome.Verified, result.Outcome);
        Assert.True(result.Envelope!.IsLiveMode);
    }

    [Fact]
    public void The_unconfigured_verifier_refuses_everything_and_says_why()
    {
        var payload = SamplePayload();

        var result = new UnconfiguredWebhookSignatureVerifier(
                NullLogger<UnconfiguredWebhookSignatureVerifier>.Instance)
            .Verify(payload, Sign(payload));

        // Note that the payload here is CORRECTLY SIGNED and is still refused. There is no
        // "well, it looks fine" path: with no secret configured there is nothing to check it
        // against, so the only honest answer is that we cannot tell.
        Assert.Equal(WebhookVerificationOutcome.NotConfigured, result.Outcome);
        Assert.Null(result.Envelope);
    }
}
