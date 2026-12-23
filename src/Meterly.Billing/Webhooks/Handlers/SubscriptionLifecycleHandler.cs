using Meterly.Billing.Catalog;
using Meterly.Core.Catalog;
using Meterly.Core.Customers;
using Meterly.Core.Integration;
using Meterly.Core.Subscriptions;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Meterly.Billing.Webhooks.Handlers;

/// <summary>
/// Keeps the local subscription replica in step with Stripe.
/// </summary>
/// <remarks>
/// ONE HANDLER FOR THREE EVENT TYPES, because created, updated and deleted all carry the same
/// subscription object and all do the same thing with it: apply the snapshot. `deleted` is not
/// a deletion — Stripe sends the object with status `canceled`, and the row is kept forever
/// for the invoice history and the admin timeline. Writing three classes that differ only by a
/// string constant would be three places for the reconciliation rule to drift apart.
///
/// WHAT MAKES THIS SAFE TO RUN TWICE, which it must be: nothing here increments or appends.
/// The snapshot is assigned wholesale, the plan is only changed when it actually differs, and
/// the watermark is monotonic. Running the same event twice lands in the same state.
/// </remarks>
public sealed class SubscriptionLifecycleHandler(
    MeterlyDbContext db,
    PlanCatalogue catalogue,
    ILogger<SubscriptionLifecycleHandler> logger)
    : IWebhookEventHandler
{
    public IReadOnlyCollection<string> EventTypes { get; } =
    [
        "customer.subscription.created",
        "customer.subscription.updated",
        "customer.subscription.deleted",
    ];

    public async Task<WebhookHandlerResult> HandleAsync(
        WebhookEvent inboxEvent,
        CancellationToken cancellationToken)
    {
        var snapshot = StripeSubscriptionMapper.Map(
            StripeEventPayloadReader.Read<Stripe.Subscription>(inboxEvent));

        var local = await db.Subscriptions
            .Include(s => s.Customer)
            .FirstOrDefaultAsync(
                s => s.StripeSubscriptionId == snapshot.StripeSubscriptionId,
                cancellationToken);

        if (local is null)
        {
            var created = await CreateAsync(inboxEvent, snapshot, cancellationToken);

            if (!created.WasApplied)
            {
                return created;
            }
        }
        else
        {
            // THE ORDERING GUARD. Checked only for a row that already exists, because there
            // is nothing for a first event to be stale against — and refusing it would strand
            // the subscription with no local row at all.
            if (!local.ShouldApply(inboxEvent.EventCreatedAt))
            {
                logger.LogInformation(
                    "Skipping webhook event {StripeEventId} for subscription {SubscriptionId}: it " +
                    "was created at {EventCreatedAt} but this row already has event " +
                    "{LastSyncedEventId} from {LastSyncedEventAt} applied.",
                    inboxEvent.StripeEventId,
                    snapshot.StripeSubscriptionId,
                    inboxEvent.EventCreatedAt,
                    local.LastSyncedEventId,
                    local.LastSyncedEventAt);

                // Skipped, not failed. The event is not broken and a retry would reach the
                // same conclusion; the row stays in the inbox as evidence that it arrived.
                return WebhookHandlerResult.Skipped(
                    $"Stale: an event from {local.LastSyncedEventAt:O} is already applied.",
                    snapshot.StripeSubscriptionId);
            }

            await ApplyPlanChangeAsync(local, snapshot, cancellationToken);

            Apply(local, inboxEvent, snapshot);
        }

        await db.SaveChangesAsync(cancellationToken);

        return WebhookHandlerResult.Applied(snapshot.StripeSubscriptionId);
    }

    /// <summary>
    /// Creates the local row for a subscription seen for the first time.
    /// </summary>
    /// <remarks>
    /// Returns a Skipped result rather than throwing when the subscription provably has
    /// nothing to do with this deployment, and throws when it looks like ours but the data is
    /// not there yet. The difference matters: a throw means eight retries and then a
    /// dead-letter, which is right for "should exist, does not", and wrong for "belongs to
    /// somebody else's Stripe account" — a situation that is common in test mode, where two
    /// developers can easily point webhooks at the same tunnel.
    /// </remarks>
    private async Task<WebhookHandlerResult> CreateAsync(
        WebhookEvent inboxEvent,
        StripeSubscriptionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var customer = await FindCustomerAsync(snapshot, cancellationToken);

        if (customer is null)
        {
            logger.LogWarning(
                "Webhook event {StripeEventId} describes subscription {SubscriptionId} for Stripe " +
                "customer {StripeCustomerId}, which matches no Meterly customer. Skipping.",
                inboxEvent.StripeEventId,
                snapshot.StripeSubscriptionId,
                snapshot.StripeCustomerId);

            return WebhookHandlerResult.Skipped(
                $"No Meterly customer matches Stripe customer '{snapshot.StripeCustomerId}'. This " +
                "subscription was not created by this application.",
                snapshot.StripeSubscriptionId);
        }

        var plan = await FindPlanAsync(snapshot.PriceId, cancellationToken);

        if (plan is null)
        {
            // A new row cannot exist without a plan — PlanId is required, and a subscription
            // attached to the wrong plan grants the wrong quota. So this throws: it becomes a
            // dead-lettered row naming the price id, which is exactly the signal an operator
            // needs to add the price to configuration and requeue.
            throw new InvalidOperationException(
                $"Subscription {snapshot.StripeSubscriptionId} is on price " +
                $"'{snapshot.PriceId}', which is not in this deployment's plan configuration. " +
                "Add it to the Plans section and requeue this event.");
        }

        var subscription = new Subscription(
            customer,
            plan,
            snapshot.StripeSubscriptionId,
            snapshot.Status);

        db.Subscriptions.Add(subscription);

        Apply(subscription, inboxEvent, snapshot);

        logger.LogInformation(
            "Created local subscription {SubscriptionId} for customer {CustomerId} on plan " +
            "{PlanKey} with status {Status}.",
            snapshot.StripeSubscriptionId,
            customer.Id,
            plan.Key,
            snapshot.Status);

        return WebhookHandlerResult.Applied(snapshot.StripeSubscriptionId);
    }

    /// <summary>
    /// Moves an existing subscription onto a different plan when Stripe says its price changed.
    /// </summary>
    /// <remarks>
    /// THIS IS THE UPGRADE PATH and it is easy to leave out, because every status field still
    /// updates correctly without it. The symptom appears later and somewhere else: a customer
    /// upgrades to Scale, pays the prorated difference, and their quota stays at Pro's 50,000
    /// calls because the local row still points at the old Plan. Billing is right, the product
    /// is wrong, and nothing in the billing code looks broken.
    ///
    /// WHY AN UNRESOLVED PRICE IS A WARNING HERE AND A THROW WHEN CREATING: a row that already
    /// exists has a valid plan, so a status change can be applied without knowing the new
    /// price — refusing it would mean a cancellation on an unrecognised price never gets
    /// recorded, which is strictly worse than recording it against the old plan and saying so.
    /// Phase 5's reconciliation is what catches the mismatch; a dead-lettered cancellation
    /// catches nothing.
    /// </remarks>
    private async Task ApplyPlanChangeAsync(
        Subscription subscription,
        StripeSubscriptionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var plan = await FindPlanAsync(snapshot.PriceId, cancellationToken);

        if (plan is null)
        {
            logger.LogWarning(
                "Subscription {SubscriptionId} reports price '{PriceId}', which is not in this " +
                "deployment's plan configuration. Applying the status snapshot but leaving the " +
                "plan as it was; this will show as a mismatch in reconciliation.",
                snapshot.StripeSubscriptionId,
                snapshot.PriceId);

            return;
        }

        if (plan.Id == subscription.PlanId)
        {
            return;
        }

        logger.LogInformation(
            "Subscription {SubscriptionId} moved from plan {OldPlanId} to {NewPlanKey}.",
            snapshot.StripeSubscriptionId,
            subscription.PlanId,
            plan.Key);

        subscription.ChangePlan(plan);
    }

    /// <summary>
    /// Applies the snapshot and advances the watermark.
    /// </summary>
    /// <remarks>
    /// The watermark is advanced in the SAME unit of work as the snapshot, never separately.
    /// Advance it first and a crash leaves a row that refuses the event it never applied;
    /// advance it later and a crash leaves the event applied with no record of it, so the
    /// next stale delivery is accepted. One transaction removes both windows.
    /// </remarks>
    private void Apply(
        Subscription subscription,
        WebhookEvent inboxEvent,
        StripeSubscriptionSnapshot snapshot)
    {
        subscription.ApplyProviderSnapshot(
            snapshot.Status,
            snapshot.CurrentPeriodStart,
            snapshot.CurrentPeriodEnd,
            snapshot.TrialEndsAt,
            snapshot.CancelAtPeriodEnd,
            snapshot.CanceledAt,
            snapshot.EndedAt);

        subscription.MarkSynced(inboxEvent.StripeEventId, inboxEvent.EventCreatedAt);

        // Linking here as well as in the checkout handler is not redundant. Either event can
        // arrive first, and a customer with no provider id cannot be found by the next event
        // that only knows the Stripe id. LinkToProvider refuses to repoint an already-linked
        // customer, so the second caller is a no-op rather than a conflict.
        if (!string.IsNullOrWhiteSpace(snapshot.StripeCustomerId))
        {
            subscription.Customer.LinkToProvider(snapshot.StripeCustomerId);
        }
    }

    /// <summary>
    /// Finds the Meterly customer this subscription belongs to.
    /// </summary>
    /// <remarks>
    /// TWO ROUTES, IN THIS ORDER, because webhook delivery order is not guaranteed and each
    /// route fails in a case the other covers:
    ///
    ///   1. The checkout attempt id, which Phase 2 wrote into subscription metadata. This
    ///      works even when `customer.subscription.created` overtakes
    ///      `checkout.session.completed` — which is the case the obvious lookup gets wrong,
    ///      because at that moment the customer has no StripeCustomerId yet.
    ///
    ///   2. The Stripe customer id, for a subscription created outside a Meterly checkout:
    ///      the Customer Portal, a plan change made in the dashboard, or a renewal of an
    ///      older subscription whose attempt row has been pruned.
    ///
    /// Metadata first, specifically: it identifies OUR record directly, whereas the Stripe
    /// customer id requires the link to have already been made by another event.
    /// </remarks>
    private async Task<Customer?> FindCustomerAsync(
        StripeSubscriptionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        if (snapshot.AttemptId is { } attemptId)
        {
            var customer = await db.CheckoutAttempts
                .Where(a => a.Id == attemptId)
                .Select(a => a.Customer)
                .FirstOrDefaultAsync(cancellationToken);

            if (customer is not null)
            {
                return customer;
            }

            logger.LogWarning(
                "Subscription {SubscriptionId} carries checkout attempt id {AttemptId} in its " +
                "metadata, but no such attempt exists. Falling back to the Stripe customer id.",
                snapshot.StripeSubscriptionId,
                attemptId);
        }

        if (string.IsNullOrWhiteSpace(snapshot.StripeCustomerId))
        {
            return null;
        }

        return await db.Customers
            .FirstOrDefaultAsync(
                c => c.StripeCustomerId == snapshot.StripeCustomerId,
                cancellationToken);
    }

    /// <summary>Maps the subscription's price id to a local Plan row.</summary>
    private async Task<Plan?> FindPlanAsync(string? priceId, CancellationToken cancellationToken)
    {
        var cataloguePlan = catalogue.ResolveByPriceId(priceId);

        if (cataloguePlan is null)
        {
            return null;
        }

        // The catalogue maps price id -> (tier, interval); the Plan ROW is what the foreign
        // key needs. Matched on the pair rather than on a name, because names are display
        // text and change without anyone thinking of it as a billing change.
        return await db.Plans
            .FirstOrDefaultAsync(
                p => p.Key == cataloguePlan.Key && p.Interval == cataloguePlan.Interval,
                cancellationToken);
    }
}
