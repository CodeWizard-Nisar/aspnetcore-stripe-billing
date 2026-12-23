using System.Net;
using System.Text;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Endpoints;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stripe;

namespace Meterly.Tests.Web;

/// <summary>
/// What the endpoint writes down, driven over real HTTP against a real relational engine.
/// </summary>
/// <remarks>
/// These use <c>useRelationalDatabase: true</c> because their claims are about the DATABASE.
/// Run the duplicate test against the EF in-memory provider and it passes while the unique
/// index does not exist — a green test asserting a mechanism that is absent, which is worse
/// than no test, because it is believed.
/// </remarks>
public sealed class WebhookInboxEndpointTests
{
    private const string TestSigningSecret = "whsec_meterly_tests_only";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Payload(
        string id = "evt_1QxInboxTest",
        string type = "customer.subscription.created",
        long created = 1773480000,
        string apiVersion = "2025-11-17.clover",
        bool liveMode = false) =>
        $$"""
        {
          "id": "{{id}}",
          "object": "event",
          "api_version": "{{apiVersion}}",
          "created": {{created}},
          "livemode": {{(liveMode ? "true" : "false")}},
          "type": "{{type}}",
          "data": { "object": { "id": "sub_1QxInbox", "object": "subscription" } }
        }
        """;

    private static HttpRequestMessage Delivery(string payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, WebhookEndpoints.StripeRoute)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        request.Headers.Add(
            "Stripe-Signature",
            EventUtility.GenerateSignatureHeader(payload, TestSigningSecret));

        return request;
    }

    private static async Task<List<WebhookEvent>> ReadInboxAsync(MeterlyWebFactory factory)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MeterlyDbContext>();

        return await db.WebhookEvents.AsNoTracking().ToListAsync(Ct);
    }

    [Fact]
    public async Task A_verified_delivery_is_stored_as_one_pending_row()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        var payload = Payload(id: "evt_stored", type: "invoice.paid", created: 1773480123);

        using var response = await client.SendAsync(Delivery(payload), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = Assert.Single(await ReadInboxAsync(factory));

        Assert.Equal("evt_stored", stored.StripeEventId);
        Assert.Equal("invoice.paid", stored.EventType);
        Assert.Equal(WebhookProcessingStatus.Pending, stored.Status);

        // Pending and untouched: no attempt has been made, because making one is not this
        // endpoint's job. A row that arrived already Processing would mean the response was
        // waiting on work, which is the exact failure the inbox exists to prevent.
        Assert.Equal(0, stored.AttemptCount);
        Assert.Null(stored.ProcessedAt);
        Assert.Null(stored.LastError);
    }

    [Fact]
    public async Task The_payload_is_stored_byte_for_byte_as_received()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        // Awkward formatting again, for a second reason. In the step 1 test it proved the
        // body reached the verifier unparsed. Here it proves the body reached the DATABASE
        // unparsed — which is what makes a replay possible, because the stored bytes are the
        // only form the signature can ever be re-checked against.
        const string AwkwardPayload =
            "{\"type\":\"charge.refunded\",   \"livemode\":false,\n" +
            "\"created\":1773480000,\"id\":\"evt_verbatim\",\n" +
            "  \"object\" : \"event\" ,\"api_version\":\"2025-11-17.clover\",\n" +
            "\"data\":{\"object\":{\"description\":\"caf\\u00e9 plan\"}}}";

        using var response = await client.SendAsync(Delivery(AwkwardPayload), Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = Assert.Single(await ReadInboxAsync(factory));

        Assert.Equal(AwkwardPayload, stored.Payload);
    }

    [Fact]
    public async Task A_redelivery_of_the_same_event_is_acknowledged_and_stored_only_once()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        var payload = Payload(id: "evt_redelivered");

        // Signed twice, independently: two genuinely distinct HTTP requests with different
        // signature timestamps, exactly as Stripe's retry produces. Not the same bytes
        // replayed, which the timestamp tolerance would have caught for a different reason.
        using var first = await client.SendAsync(Delivery(payload), Ct);
        using var second = await client.SendAsync(Delivery(payload), Ct);

        // BOTH are 200. A duplicate is a success from Stripe's point of view — we have the
        // event. Answering the retry with an error would make Stripe keep retrying something
        // we already hold.
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var stored = Assert.Single(await ReadInboxAsync(factory));

        Assert.Equal("evt_redelivered", stored.StripeEventId);
    }

    [Fact]
    public async Task A_redelivery_does_not_disturb_the_existing_row()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        var payload = Payload(id: "evt_untouched");

        using (var first = await client.SendAsync(Delivery(payload), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        }

        var before = Assert.Single(await ReadInboxAsync(factory));

        using (var second = await client.SendAsync(Delivery(payload), Ct))
        {
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        }

        var after = Assert.Single(await ReadInboxAsync(factory));

        // Same row, same id, same arrival time, same attempt count. The row may be mid-flight
        // in a worker when a redelivery lands, so touching it from the HTTP endpoint would
        // mean two writers on one row with no coordination between them.
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.ReceivedAt, after.ReceivedAt);
        Assert.Equal(before.AttemptCount, after.AttemptCount);
        Assert.Equal(before.Status, after.Status);
    }

    [Fact]
    public async Task Distinct_events_each_get_their_own_row()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        foreach (var id in new[] { "evt_a", "evt_b", "evt_c" })
        {
            using var response = await client.SendAsync(Delivery(Payload(id: id)), Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        var stored = await ReadInboxAsync(factory);

        Assert.Equal(3, stored.Count);
        Assert.Equal(3, stored.Select(e => e.StripeEventId).Distinct().Count());
    }

    [Fact]
    public async Task A_rejected_delivery_writes_nothing()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        var payload = Payload(id: "evt_never_stored");

        var forged = new HttpRequestMessage(HttpMethod.Post, WebhookEndpoints.StripeRoute)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };

        forged.Headers.Add(
            "Stripe-Signature",
            EventUtility.GenerateSignatureHeader(payload, "whsec_not_our_secret"));

        using var response = await client.SendAsync(forged, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        // The inbox is for events we have PROVEN came from Stripe. Storing unverified bodies
        // "just in case" would turn the one table the processor trusts into a table anyone on
        // the internet can write to.
        Assert.Empty(await ReadInboxAsync(factory));
    }

    [Fact]
    public async Task The_event_timestamps_are_kept_separately()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        var created = DateTimeOffset.UtcNow.AddMinutes(-30);

        using var response = await client.SendAsync(
            Delivery(Payload(id: "evt_timestamps", created: created.ToUnixTimeSeconds())),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = Assert.Single(await ReadInboxAsync(factory));

        // Stripe's created, not ours, and the two must not be the same number. This half-hour
        // gap is what a retried delivery looks like, and step 4's high-water mark compares
        // EventCreatedAt specifically — fill it from the clock and the out-of-order defence
        // silently becomes an arrival-order defence, which is the thing that does not work.
        Assert.Equal(created.ToUnixTimeSeconds(), stored.EventCreatedAt.ToUnixTimeSeconds());
        Assert.True(stored.ReceivedAt > stored.EventCreatedAt);
    }

    [Fact]
    public async Task A_live_mode_event_is_stored_and_flagged()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(
            Delivery(Payload(id: "evt_livemode", liveMode: true)),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = Assert.Single(await ReadInboxAsync(factory));

        // Stored, flagged, and left for the processor to refuse. The row is the evidence —
        // "a live endpoint is pointed at this deployment" is a question answerable with a
        // query rather than only from a log nobody kept.
        Assert.True(stored.IsLiveMode);
    }

    [Fact]
    public async Task An_unknown_event_type_is_stored_rather_than_refused()
    {
        using var factory = new MeterlyWebFactory(useRelationalDatabase: true);
        using var client = factory.CreateClient();

        using var response = await client.SendAsync(
            Delivery(Payload(id: "evt_unknown", type: "some.event.invented.next.year")),
            Ct);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var stored = Assert.Single(await ReadInboxAsync(factory));

        Assert.Equal("some.event.invented.next.year", stored.EventType);
    }
}
