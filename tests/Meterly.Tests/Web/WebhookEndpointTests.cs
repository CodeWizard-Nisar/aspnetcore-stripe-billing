using System.Net;
using System.Text;
using Meterly.Web.Endpoints;
using Stripe;

namespace Meterly.Tests.Web;

/// <summary>
/// Drives the real webhook endpoint over HTTP.
/// </summary>
/// <remarks>
/// WHY THESE ARE NOT UNIT TESTS, given that the verifier already has its own: almost every
/// interesting property of this endpoint lives in the plumbing rather than the handler.
/// Whether the endpoint is reachable without a cookie depends on it NOT being inside the
/// authorized "/billing" group. Whether the signature verifies at all depends on the body
/// reaching the handler unparsed, which depends on the handler signature having no bound
/// parameter. A unit test of the handler method passes cheerfully while both are broken, and
/// the production symptom of either is "every Stripe delivery fails" — which is the exact
/// failure this phase exists to prevent.
/// </remarks>
public sealed class WebhookEndpointTests
{
    /// <summary>Matches the value MeterlyWebFactory puts in configuration.</summary>
    private const string TestSigningSecret = "whsec_meterly_tests_only";

    private const string SamplePayload = """
        {
          "id": "evt_1QxEndpointTest",
          "object": "event",
          "api_version": "2025-11-17.clover",
          "created": 1773480000,
          "livemode": false,
          "type": "checkout.session.completed",
          "data": { "object": { "id": "cs_test_123", "object": "checkout.session" } }
        }
        """;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Builds a delivery the way Stripe does: raw JSON body plus a Stripe-Signature header.
    /// </summary>
    /// <remarks>
    /// Signed with the real current time rather than a fixed instant, because the in-memory
    /// host runs on TimeProvider.System. The tolerance cases are covered as unit tests, where
    /// the clock is an argument.
    /// </remarks>
    private static HttpRequestMessage Delivery(
        string payload,
        string? signatureHeader = null,
        bool sign = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, WebhookEndpoints.StripeRoute)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        var header = signatureHeader
            ?? (sign ? EventUtility.GenerateSignatureHeader(payload, TestSigningSecret) : null);

        if (header is not null)
        {
            request.Headers.Add("Stripe-Signature", header);
        }

        return request;
    }

    [Fact]
    public async Task A_correctly_signed_delivery_is_accepted()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Delivery(SamplePayload), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_endpoint_is_reachable_with_no_authentication_at_all()
    {
        using var factory = new MeterlyWebFactory { IsAuthenticated = false };
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Delivery(SamplePayload), Ct);

        // THE WIRING TEST. Stripe has no cookie and will never have one. If this endpoint
        // ever drifts inside a group carrying RequireAuthorization, the response becomes a 302
        // to the sign-in page, Stripe records every delivery as failed, and the first symptom
        // is subscriptions that never activate.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task The_body_is_verified_exactly_as_received_and_not_as_reserialised()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        // Deliberately awkward but entirely valid JSON: keys out of Stripe's usual order,
        // ragged whitespace, a unicode escape, and a number written with a trailing zero.
        // Every one of those survives a byte-for-byte read and none of them survives a
        // deserialise-then-reserialise round trip.
        //
        // So this test does not assert "the endpoint parses JSON". It asserts that NOTHING
        // parsed the body before the signature was checked — which is a property of the
        // handler's signature, not of its code, and is the single most common way a webhook
        // integration fails on its first day.
        const string AwkwardPayload =
            "{\"type\":\"invoice.paid\",   \"livemode\":false,\n" +
            "\"created\":1773480000,\"id\":\"evt_1QxAwkward\",\n" +
            "  \"object\" : \"event\" ,\"api_version\":\"2025-11-17.clover\",\n" +
            "\"data\":{\"object\":{\"description\":\"caf\\u00e9 plan\",\"amount\":2900}}}";

        using var response = await client.SendAsync(Delivery(AwkwardPayload), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_delivery_with_no_signature_header_is_rejected()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Delivery(SamplePayload, sign: false), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_delivery_signed_with_the_wrong_secret_is_rejected()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        var forged = EventUtility.GenerateSignatureHeader(SamplePayload, "whsec_not_our_secret");

        using var response = await client.SendAsync(
            Delivery(SamplePayload, signatureHeader: forged),
            Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("t=1773480000")]
    [InlineData("v1=deadbeef")]
    [InlineData("garbage")]
    [InlineData("t=,v1=")]
    public async Task A_malformed_signature_header_is_rejected_without_throwing(string header)
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(
            Delivery(SamplePayload, signatureHeader: header),
            Ct);

        // 400, never 500. Stripe.net throws on an unparseable header, and an uncaught throw
        // here would be a 500 — which Stripe retries, which means anyone can make this
        // endpoint generate unbounded retry traffic and a page for whoever owns the alerts.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_correctly_signed_body_that_is_not_an_event_is_rejected()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Delivery("{\"hello\":\"world\"}"), Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task A_live_mode_event_is_accepted_rather_than_refused()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        var livePayload = SamplePayload.Replace(
            "\"livemode\": false",
            "\"livemode\": true",
            StringComparison.Ordinal);

        Assert.Contains("\"livemode\": true", livePayload, StringComparison.Ordinal);

        using var response = await client.SendAsync(Delivery(livePayload), Ct);

        // 200, and a Critical log line. Refusing would be the instinctive choice and the wrong
        // one: a non-2xx hands the problem to Stripe's retry queue, where it is invisible,
        // instead of to a human. The processor is where a live event gets refused, and by then
        // there is a row somebody can see.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_deployment_with_no_stripe_configuration_returns_503_so_stripe_retries()
    {
        // Both secrets blank, which is the only reachable version of this state: a secret key
        // with no signing secret fails StripeOptions.Validate at startup and the application
        // does not boot at all. This models a freshly cloned repository.
        using var factory = new MeterlyWebFactory(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = string.Empty,
            ["Stripe:PublishableKey"] = string.Empty,
            ["Stripe:WebhookSigningSecret"] = string.Empty,
        });

        using var client = factory.CreateClient();

        using var response = await client.SendAsync(Delivery(SamplePayload), Ct);

        // 503 and NOT 400, and not 200 either. The event is real; we are the broken part.
        // 503 keeps it in Stripe's retry queue, so restoring the secret drains the backlog
        // on its own. A 200 here would acknowledge and discard three days of billing events
        // while looking perfectly healthy in the dashboard.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task A_get_request_to_the_webhook_path_is_not_allowed()
    {
        using var factory = new MeterlyWebFactory();
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(WebhookEndpoints.StripeRoute, Ct);

        // Routed as POST only. Worth pinning because a browser visiting the URL out of
        // curiosity should not be able to reach handler code at all.
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }
}
