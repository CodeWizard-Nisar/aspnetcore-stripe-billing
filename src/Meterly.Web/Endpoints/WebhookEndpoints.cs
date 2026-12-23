using System.Text;
using Meterly.Billing.Webhooks;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Endpoints;

/// <summary>
/// The Stripe webhook receiver.
/// </summary>
/// <remarks>
/// THIS IS THE MOST PRIVILEGED ENDPOINT IN THE APPLICATION, and it is the only one with no
/// authentication, no session and no user. By the end of Phase 3 the events that arrive here
/// are what grant subscriptions, extend access, mark invoices paid and credit usage packs.
/// Everything a customer could otherwise only obtain by paying, this endpoint can hand out.
/// It is therefore worth being blunt about what protects it: one HMAC over the request body,
/// and nothing else.
///
/// WHAT THIS ENDPOINT IS FOR, stated narrowly, because the narrowness is the design: it
/// decides whether a delivery is authentic, writes it down, and returns 200. It does not
/// apply the event. It does not look up a customer. It does not know what
/// `customer.subscription.updated` means. The processor does all of that, out of band, in
/// step 3.
///
/// WHY THAT SPLIT IS NOT OPTIONAL — the failure it avoids is specific and worth carrying
/// around. Stripe treats a delivery as failed if the endpoint has not responded within its
/// timeout, and retries with backoff for up to three days. Now put real work inline: look up
/// the customer, update the subscription, write an invoice, send an email. On a slow day
/// that exceeds the timeout. Stripe records a failure and redelivers — so a second copy of
/// your handler starts while the first is still running, both doing the non-idempotent
/// parts, contending on the same rows. Duplicate emails, duplicate grants, deadlocks. And
/// the work SUCCEEDED both times; only the response was late. You cannot fix that by making
/// the handler faster, because "fast enough" is not a property you control. You fix it by
/// making the response independent of the work, which means the response cannot wait for the
/// work, which means an inbox.
///
/// LOCAL DEVELOPMENT NOTE: app.UseHttpsRedirection() will answer a plain-HTTP delivery with a
/// 307, and the Stripe CLI does not follow it — the event shows as failed with no request
/// reaching this code. Point `stripe listen --forward-to` at the HTTPS URL. Step 5 documents
/// the full recipe.
/// </remarks>
public static class WebhookEndpoints
{
    /// <summary>The path Stripe is configured to POST to. Also used by the tests.</summary>
    public const string StripeRoute = "/webhooks/stripe";

    /// <summary>
    /// The largest body we will read, in bytes.
    /// </summary>
    /// <remarks>
    /// Kestrel's default is 30 MB, which is a sensible default for file uploads and a bad one
    /// for an unauthenticated endpoint that buffers the entire body into memory before it can
    /// do anything with it — and it MUST buffer, because the signature covers the whole body,
    /// so there is nothing useful to do with a partial read.
    ///
    /// That combination is the thing to notice: "unauthenticated" and "buffers the whole
    /// request" together are a memory-exhaustion lever anyone on the internet can pull, and
    /// they can pull it in parallel. Note that the HMAC itself is not the expensive part —
    /// hashing a megabyte takes a couple of milliseconds — the memory is. 1 MiB is roughly a
    /// hundred times the size of a realistic Stripe event and still small enough that a flood
    /// of them is a bandwidth problem rather than an out-of-memory one.
    /// </remarks>
    private const long MaxPayloadBytes = 1024 * 1024;

    /// <summary>
    /// Strict UTF-8: no BOM on the way out, and an exception rather than a replacement
    /// character on the way in.
    /// </summary>
    /// <remarks>
    /// The default UTF8Encoding silently replaces an invalid byte sequence with U+FFFD. That
    /// is the right behaviour almost everywhere and exactly the wrong behaviour here: the
    /// signature was computed over the bytes Stripe sent, so a decode that quietly alters
    /// them produces a string whose HMAC cannot match, and the symptom is "signature
    /// verification failed" with a perfectly valid secret. Throwing instead turns a
    /// mysterious security failure into an honest 400 about a malformed body.
    ///
    /// In practice Stripe always sends well-formed UTF-8, so this branch exists to be
    /// correct rather than to be hit. It earns its place by eliminating a whole category of
    /// wrong answer during debugging.
    /// </remarks>
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        // Deliberately NOT inside the "/billing" group. That group carries
        // RequireAuthorization, and Stripe has no cookie — putting this endpoint there would
        // produce a 302 to the sign-in page, which Stripe would record as a failed delivery.
        //
        // Antiforgery is not a concern here despite this being an unauthenticated POST: in
        // minimal APIs the antiforgery middleware only applies to endpoints that bind form
        // data, and this one reads the raw stream. There is also nothing for CSRF to abuse —
        // the endpoint trusts a signature, not an ambient cookie, so a victim's browser
        // cannot be tricked into producing a valid request.
        app.MapPost(StripeRoute, ReceiveStripeEventAsync)
            // Explicit, even though nothing currently requires authorization globally. It
            // states the intent, and it keeps working if somebody later adds a fallback
            // authorization policy — at which point the failure mode without this line is
            // every webhook silently redirecting to a login page.
            .AllowAnonymous()
            .WithName("StripeWebhook")
            .WithSummary("Receives Stripe webhook deliveries: verifies the signature, stores one inbox row, returns 200.");

        return app;
    }

    private static async Task<IResult> ReceiveStripeEventAsync(
        HttpRequest httpRequest,
        IWebhookSignatureVerifier verifier,
        MeterlyDbContext db,
        TimeProvider timeProvider,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger(typeof(WebhookEndpoints));

        // Narrow the limit before a single byte is read. The feature turns read-only once
        // reading begins, which is why this is the first statement and not a guard further
        // down — and why the null/read-only check is tolerated rather than asserted: some
        // hosts (including the in-memory test server) do not surface the feature at all.
        var bodySizeFeature = httpRequest.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();

        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = MaxPayloadBytes;
        }

        string payload;

        try
        {
            payload = await ReadRawBodyAsync(httpRequest.Body, cancellationToken);
        }
        catch (BadHttpRequestException tooLarge)
        {
            // Kestrel aborts the read once the limit above is exceeded. Warning rather than
            // Error: a real Stripe event will never be this big, so this is either a probe or
            // a misdirected client, and neither is our bug.
            logger.LogWarning(
                tooLarge,
                "Rejected a webhook delivery larger than {LimitBytes} bytes.",
                MaxPayloadBytes);

            return TypedResults.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (DecoderFallbackException invalidBytes)
        {
            logger.LogWarning(
                invalidBytes,
                "Rejected a webhook delivery whose body is not valid UTF-8.");

            return TypedResults.Text(
                "Request body is not valid UTF-8.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        // One header value, not the joined collection. A duplicated Stripe-Signature header
        // would otherwise be concatenated with a comma — which happens to be the separator
        // INSIDE the header's own "t=...,v1=..." format, so the result parses as a valid
        // header with nonsense in it. Taking the first value keeps a misbehaving proxy from
        // producing a confusing verification failure instead of a clear one.
        var signatureHeader = httpRequest.Headers["Stripe-Signature"].FirstOrDefault();

        var verification = verifier.Verify(payload, signatureHeader);

        if (!verification.IsVerified)
        {
            return RejectDelivery(verification, logger);
        }

        var envelope = verification.Envelope;

        // A live-mode event reaching a test-mode deployment is not a routine mismatch — it
        // means a live endpoint in somebody's Stripe dashboard is pointed at this process.
        // It is logged rather than rejected because rejecting would hide it behind Stripe's
        // retry machinery; the event is accepted, recorded, and step 3's processor refuses to
        // act on it. Critical, because the correct response is to go and delete that
        // endpoint, today.
        if (envelope.IsLiveMode)
        {
            logger.LogCritical(
                "Received a LIVE MODE webhook event {StripeEventId} ({EventType}). Meterly is " +
                "a test-mode project: a live webhook endpoint is pointed at this deployment " +
                "and should be removed.",
                envelope.EventId,
                envelope.EventType);
        }

        // ===== THE INBOX. One INSERT, and then 200. =====
        //
        // The payload goes in verbatim — the same string the signature was computed over, not
        // a projection of it. A handler with a bug is fixed by correcting the code and
        // replaying the event, and you can only replay what you kept.
        //
        // ReceivedAt comes from the clock; EventCreatedAt comes from Stripe. Keeping both is
        // not redundancy: the gap between them IS the out-of-order problem. An event created
        // at 10:00:01 can arrive at 10:05 after a retry, long after one created at 10:00:04
        // arrived on time. Step 4 orders by created and would have nothing to order by if
        // this collapsed into a single timestamp.
        var inboxEvent = new WebhookEvent(
            stripeEventId: envelope.EventId,
            eventType: envelope.EventType,
            payload: payload,
            eventCreatedAt: envelope.EventCreatedAt,
            receivedAt: timeProvider.GetUtcNow(),
            apiVersion: envelope.ApiVersion,
            isLiveMode: envelope.IsLiveMode);

        db.WebhookEvents.Add(inboxEvent);

        try
        {
            // CancellationToken.None, deliberately, and for a different reason from Phase 2's
            // RecordFailureAsync. If Stripe has already timed out and dropped the connection,
            // the ambient token is cancelled — and honouring it here would abandon the only
            // copy of the event we will ever hold in the one moment it mattered. The write is
            // bounded, it is a single INSERT, and finishing it means Stripe's retry arrives to
            // find the event already recorded.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateException exception)
        {
            // The unit of work is over either way, so stop tracking the failed insert before
            // doing anything else. Leave it Added and any later SaveChanges on this context
            // would try the same doomed INSERT again.
            db.ChangeTracker.Clear();

            // DUPLICATE DETECTION WITHOUT AN ERROR NUMBER, which is the decision in this
            // block worth arguing about.
            //
            // The textbook version matches on SQL Server's 2601/2627 by reaching into
            // DbUpdateException.InnerException and casting it to SqlException. It works, and
            // it has two costs. It welds the endpoint to one database engine — the same code
            // on PostgreSQL or SQLite silently stops recognising duplicates and starts
            // returning 500 for every redelivery. And a SqlException cannot be constructed in
            // a test, so the single most important branch in this file becomes the one branch
            // no test can reach.
            //
            // Asking the database instead is engine-agnostic and says what we actually mean:
            // the insert failed, so is the event nonetheless on file? If yes, this was a
            // redelivery and Stripe is owed a 200. If no, something else broke — a dead
            // connection, a full disk — and that must become a 500 so Stripe retries. One
            // extra SELECT, only ever on the failure path.
            var alreadyStored = await db.WebhookEvents
                .AsNoTracking()
                .AnyAsync(w => w.StripeEventId == envelope.EventId, CancellationToken.None);

            if (!alreadyStored)
            {
                // Not a duplicate, so we have genuinely failed to record a real event.
                // Critical, and rethrown on purpose: the 500 it becomes is what puts the
                // event back in Stripe's retry queue, which is the only place it still exists.
                logger.LogCritical(
                    exception,
                    "Failed to store webhook event {StripeEventId} ({EventType}) and no row " +
                    "for it exists. Returning 500 so Stripe redelivers.",
                    envelope.EventId,
                    envelope.EventType);

                throw;
            }

            // Note what does NOT happen here: nothing is updated. No counter, no timestamp,
            // no "last seen". The row may be in the middle of being processed by a worker
            // right now, and a redelivery is not news — it is Stripe asking a question we
            // have already answered.
            //
            // Information, not Warning. Duplicate deliveries are NORMAL. At-least-once means
            // a retry is the system working, not failing, and a Warning on each one would
            // make a healthy integration look sick.
            logger.LogInformation(
                "Duplicate delivery of webhook event {StripeEventId} ({EventType}); already " +
                "in the inbox, acknowledging without reprocessing.",
                envelope.EventId,
                envelope.EventType);

            return TypedResults.Ok();
        }

        logger.LogInformation(
            "Stored webhook event {StripeEventId} ({EventType}) created at {EventCreatedAt}, " +
            "api version {ApiVersion}, as inbox row {InboxId}.",
            envelope.EventId,
            envelope.EventType,
            envelope.EventCreatedAt,
            envelope.ApiVersion ?? "(unspecified)",
            inboxEvent.Id);

        // Empty 200, and the row above is the ONLY thing between verification and this line.
        // Stripe ignores the response body entirely — only the status code matters — and an
        // endpoint that tells an unauthenticated caller what it just accepted is giving away
        // more than it gains.
        return TypedResults.Ok();
    }

    /// <summary>
    /// Turns a failed verification into a status code, which is the only thing Stripe reads.
    /// </summary>
    /// <remarks>
    /// THE STATUS CODES ARE A CONVERSATION ABOUT RETRIES, not about politeness. Stripe
    /// redelivers on any non-2xx, with backoff, for up to three days, and then disables the
    /// endpoint and emails the account owner. So each code below is really answering one
    /// question: do we want this delivery again?
    ///
    ///   503 for NotConfigured — YES, we want it again. The event is real and we are the
    ///   broken part. Holding it in Stripe's retry queue is strictly better than accepting it
    ///   somewhere we cannot verify it, because when the secret is restored the backlog
    ///   drains on its own.
    ///
    ///   400 for a missing or invalid signature — NO. We have no evidence this came from
    ///   Stripe, and if it did not, Stripe is not the one retrying anyway.
    ///
    ///   400 for MalformedPayload — no, and this is the odd one: the signature passed, so it
    ///   genuinely is Stripe, but there is no event id to file it under and no reason to
    ///   expect a different body on the next attempt. The verifier logs it at Error precisely
    ///   because it should be impossible.
    ///
    /// AND THE ANSWER THAT IS WRONG, which is the common one: returning 200 for everything so
    /// that Stripe stops retrying. It works, in the sense that the delivery-failure emails
    /// stop. What it costs is the only alarm you had — rotate the signing secret and forget
    /// to update the config, and every real event is now cheerfully acknowledged and thrown
    /// away. Nothing in the dashboard looks wrong. The symptom surfaces weeks later as
    /// customers whose subscriptions never activated.
    /// </remarks>
    private static IResult RejectDelivery(WebhookVerificationResult verification, ILogger logger)
    {
        switch (verification.Outcome)
        {
            case WebhookVerificationOutcome.NotConfigured:
                // Already logged at Critical by the unconfigured verifier, which knows the
                // remedy. Not re-logged here; one incident, one log line.
                return TypedResults.Text(
                    "Webhook verification is not configured in this environment.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            case WebhookVerificationOutcome.MissingSignature:
                // Information, not Warning. An unauthenticated POST endpoint on the public
                // internet collects scanners, uptime checks and the occasional curl, none of
                // which carry this header. Warning on every one of them teaches whoever reads
                // the logs to filter out warnings from this endpoint — which is the last
                // place you want people filtering warnings.
                logger.LogInformation(
                    "Rejected a request to the webhook endpoint: {Reason}",
                    verification.Reason);

                return TypedResults.Text(
                    "Missing Stripe-Signature header.",
                    statusCode: StatusCodes.Status400BadRequest);

            case WebhookVerificationOutcome.MalformedPayload:
                return TypedResults.Text(
                    "Request body is not a readable event envelope.",
                    statusCode: StatusCodes.Status400BadRequest);

            default:
                // InvalidSignature. Logged with the exception by the verifier; nothing to add
                // here, and deliberately nothing echoed to the caller. "Your signature was
                // wrong, and here is how" is a debugging aid for us and an oracle for anyone
                // probing.
                return TypedResults.Text(
                    "Signature verification failed.",
                    statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>
    /// Reads the request body as the exact bytes received, then decodes strictly.
    /// </summary>
    /// <remarks>
    /// NOTE WHAT IS NOT IN THE HANDLER'S SIGNATURE: no [FromBody] parameter, no record type,
    /// nothing the framework would deserialise. That absence is the whole trick. A bound
    /// parameter means the framework reads and parses the stream before the handler runs, and
    /// re-serialising that object produces different bytes — different key order, different
    /// whitespace, different number formatting — whose HMAC will not match. There is no way
    /// to recover the original bytes once they are gone, so the only correct order is: read
    /// raw, verify, and parse afterwards.
    ///
    /// This is the single most common way a webhook integration fails on day one, and it
    /// fails in the most misleading way possible: the secret is right, the code looks right,
    /// and every signature is invalid.
    /// </remarks>
    private static async Task<string> ReadRawBodyAsync(Stream body, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();

        await body.CopyToAsync(buffer, cancellationToken);

        // GetBuffer over ToArray: ToArray copies, and on a 1 MiB payload under load that is a
        // second large allocation for no benefit. The buffer of a MemoryStream constructed
        // this way is publicly visible by design, so this is a documented use rather than a
        // trick.
        return StrictUtf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
