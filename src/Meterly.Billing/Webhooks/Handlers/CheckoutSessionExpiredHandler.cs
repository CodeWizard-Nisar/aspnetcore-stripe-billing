using Meterly.Core.Checkout;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Meterly.Billing.Webhooks.Handlers;

/// <summary>
/// Records that a Checkout Session expired without being paid.
/// </summary>
/// <remarks>
/// WHY THIS IS A SEPARATE CLASS from the completed handler, when both read a session and
/// touch the same attempt: they do different work. The rule written on IWebhookEventHandler is
/// that a handler may own several event types only when the work is identical for all of them
/// — the moment it needs `if (eventType == ...)` to decide, it is two handlers sharing a file.
/// This is that moment.
///
/// WHAT THIS CLOSES: Phase 2 left CheckoutAttempt.MarkExpired with no terminal guard, and
/// noted it as an open question for Phase 3. The question was where the guard belongs. It is
/// here, at the call site, not in the entity — because the entity already has IsTerminal and a
/// second definition of the same rule is how the two drift apart. More to the point, the
/// handler is the only place that can produce the right OUTCOME: a Skipped row that says, in
/// the admin log, that an expiry arrived for an attempt which had already been paid.
/// </remarks>
public sealed class CheckoutSessionExpiredHandler(
    MeterlyDbContext db,
    ILogger<CheckoutSessionExpiredHandler> logger)
    : IWebhookEventHandler
{
    public IReadOnlyCollection<string> EventTypes { get; } = ["checkout.session.expired"];

    public async Task<WebhookHandlerResult> HandleAsync(
        WebhookEvent inboxEvent,
        CancellationToken cancellationToken)
    {
        var session = StripeEventPayloadReader.Read<Stripe.Checkout.Session>(inboxEvent);

        if (!Guid.TryParse(session.ClientReferenceId, out var attemptId))
        {
            return WebhookHandlerResult.Skipped(
                $"No Meterly checkout attempt id on session '{session.Id}'.",
                session.Id);
        }

        var attempt = await db.CheckoutAttempts
            .FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);

        if (attempt is null)
        {
            // Same reasoning as the completed handler: the attempt row is committed before
            // Stripe is ever called, so a missing one means the session is not ours.
            return WebhookHandlerResult.Skipped(
                $"No Meterly checkout attempt matches client_reference_id '{attemptId}'.",
                session.Id);
        }

        if (attempt.Status == CheckoutAttemptStatus.Completed)
        {
            // THE CASE THE GUARD EXISTS FOR, and it is not hypothetical. An expiry event can
            // be delivered after a completion event — the inbox orders by Stripe's `created`
            // timestamp, but a redelivery after a 503 arrives whenever Stripe's retry schedule
            // says so. Without this, a paying customer's attempt is rewritten as Expired, and
            // every admin screen that reads the attempt then says the checkout never happened.
            logger.LogWarning(
                "Checkout session {SessionId} reports expired, but attempt {AttemptId} is already " +
                "Completed. Refusing to overwrite a completed attempt.",
                session.Id,
                attempt.Id);

            return WebhookHandlerResult.Skipped(
                "The attempt is already Completed; an expiry cannot undo a payment.",
                session.Id);
        }

        if (attempt.IsTerminal)
        {
            // Failed or already Expired. Nothing to do, and nothing wrong either.
            return WebhookHandlerResult.Skipped(
                $"The attempt is already terminal ({attempt.Status}).",
                session.Id);
        }

        attempt.MarkExpired();

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Checkout attempt {AttemptId} expired without payment (session {SessionId}, plan " +
            "{PlanKey}).",
            attempt.Id,
            session.Id,
            attempt.PlanKey);

        return WebhookHandlerResult.Applied(session.Id);
    }
}
