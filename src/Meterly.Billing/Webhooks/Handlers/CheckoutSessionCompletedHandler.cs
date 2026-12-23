using Meterly.Core.Checkout;
using Meterly.Core.Integration;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Meterly.Billing.Webhooks.Handlers;

/// <summary>
/// Closes out the checkout attempt once Stripe confirms the session completed.
/// </summary>
/// <remarks>
/// WHAT THIS HANDLER DELIBERATELY DOES NOT DO: create the subscription. The session object
/// carries only a subscription ID — a string — not the subscription itself, so building a row
/// from it would mean guessing at status and periods, or making a synchronous API call from
/// inside a webhook handler. `customer.subscription.created` carries the whole object and owns
/// that job. Two events, two responsibilities, and neither waits for the other: whichever
/// arrives first does its own part, and the subscription handler can find the customer from
/// metadata even when this one has not run yet.
///
/// NO ORDERING GUARD HERE, and the absence is deliberate rather than an omission.
/// CheckoutAttempt is not IExternallySynced: it is Meterly's own record of something Meterly
/// decided to do, not a replica of provider state. Its lifecycle runs one way, Stripe emits
/// completed and expired for the same session never both, and the terminal checks below are
/// what the watermark would otherwise be duplicating.
/// </remarks>
public sealed class CheckoutSessionCompletedHandler(
    MeterlyDbContext db,
    TimeProvider timeProvider,
    ILogger<CheckoutSessionCompletedHandler> logger)
    : IWebhookEventHandler
{
    public IReadOnlyCollection<string> EventTypes { get; } = ["checkout.session.completed"];

    public async Task<WebhookHandlerResult> HandleAsync(
        WebhookEvent inboxEvent,
        CancellationToken cancellationToken)
    {
        var session = StripeEventPayloadReader.Read<Stripe.Checkout.Session>(inboxEvent);

        if (!string.Equals(session.Mode, "subscription", StringComparison.Ordinal))
        {
            // Credit packs are one-off payments and arrive in Phase 5. Skipping names the mode
            // rather than ignoring it silently, so the admin log shows a payment we chose not
            // to apply instead of nothing at all.
            return WebhookHandlerResult.Skipped(
                $"Checkout mode '{session.Mode}' is not handled yet.",
                session.Id);
        }

        var attempt = await FindAttemptAsync(session, cancellationToken);

        if (attempt is null)
        {
            return WebhookHandlerResult.Skipped(
                $"No Meterly checkout attempt matches client_reference_id " +
                $"'{session.ClientReferenceId}'.",
                session.Id);
        }

        if (!string.IsNullOrWhiteSpace(session.CustomerId))
        {
            // Stripe created the customer during checkout; this is the first moment Meterly
            // learns its id. Without it, the Customer Portal link and every later lookup by
            // provider id have nothing to work with.
            attempt.Customer.LinkToProvider(session.CustomerId);
        }

        if (attempt.Status == CheckoutAttemptStatus.Failed)
        {
            // WORTH STOPPING ON. Phase 2 marks an attempt Failed when the call to Stripe threw
            // — but a network error on the way back means the session may have been created
            // anyway, and the customer may since have paid on it. That is what this event says
            // has happened. Stripe's word wins over our local guess, so the attempt is
            // completed, and the Warning is here because a payment taken against an attempt we
            // recorded as failed is exactly the kind of thing reconciliation exists to notice.
            logger.LogWarning(
                "Checkout attempt {AttemptId} was recorded as Failed ({FailureReason}), but Stripe " +
                "reports session {SessionId} completed. Treating it as completed: the customer has " +
                "paid. This belongs in reconciliation.",
                attempt.Id,
                attempt.FailureReason,
                session.Id);
        }

        // Already completed means a reprocessed row rather than a second payment, so the
        // status is left alone — but execution still falls through to SaveChanges, because
        // LinkToProvider above may have had work to do even on a second run. An early return
        // here would silently discard it.
        if (attempt.Status != CheckoutAttemptStatus.Completed)
        {
            attempt.MarkCompleted(timeProvider.GetUtcNow());
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Checkout attempt {AttemptId} completed for customer {CustomerId} on plan {PlanKey}; " +
            "subscription {SubscriptionId} will be created by customer.subscription.created.",
            attempt.Id,
            attempt.CustomerId,
            attempt.PlanKey,
            session.SubscriptionId);

        return WebhookHandlerResult.Applied(session.Id);
    }

    /// <summary>
    /// Finds the attempt this session was created for.
    /// </summary>
    /// <remarks>
    /// WHY A MISSING ATTEMPT IS SKIPPED RATHER THAN RETRIED, which is the opposite of the
    /// usual instinct: Phase 2 commits the attempt row BEFORE calling Stripe — the write-ahead
    /// pattern, for exactly this reason. So by the time Stripe is able to emit an event about
    /// the session, the row is committed and visible. There is no race for a retry to win.
    ///
    /// Which means a missing attempt has only one real explanation: the session was not
    /// created by this deployment. In test mode that is unremarkable — two developers pointing
    /// `stripe listen` at the same account will each receive the other's events. Retrying
    /// those eight times and dead-lettering them would fill the admin log with other people's
    /// checkouts.
    /// </remarks>
    private async Task<CheckoutAttempt?> FindAttemptAsync(
        Stripe.Checkout.Session session,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(session.ClientReferenceId, out var attemptId))
        {
            return null;
        }

        return await db.CheckoutAttempts
            .Include(a => a.Customer)
            .FirstOrDefaultAsync(a => a.Id == attemptId, cancellationToken);
    }
}
