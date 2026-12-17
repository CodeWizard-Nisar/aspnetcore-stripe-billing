using Microsoft.Extensions.Logging;
using Stripe;
using Stripe.Checkout;

namespace Meterly.Billing.Checkout;

/// <summary>
/// The one place in Meterly that asks Stripe to create a Checkout Session.
/// </summary>
public sealed class StripeCheckoutSessionGateway(
    StripeClient client,
    ILogger<StripeCheckoutSessionGateway> logger) : ICheckoutSessionGateway
{
    public async Task<CheckoutSessionResult> CreateAsync(
        CheckoutSessionRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var options = new SessionCreateOptions
        {
            Mode = "subscription",

            LineItems =
            [
                new SessionLineItemOptions
                {
                    Price = request.PriceId,
                    Quantity = 1,
                },
            ],

            SuccessUrl = request.SuccessUrl,
            CancelUrl = request.CancelUrl,

            // Exactly one of these may be set. Passing both is an API error, which is why
            // this is a conditional rather than two assignments: with a Stripe customer we
            // attach the session to them, and without one we hand Stripe the email and let
            // it create the customer during the subscription flow. Phase 3's webhook links
            // the new customer id back onto our row.
            Customer = request.StripeCustomerId,
            CustomerEmail = request.StripeCustomerId is null ? request.CustomerEmail : null,

            // Stripe echoes this back on the session and on the events about it. It is how
            // a webhook arriving later finds the attempt row that started this, without
            // our having to match on customer and price and hope.
            ClientReferenceId = request.AttemptId.ToString(),

            SubscriptionData = new SessionSubscriptionDataOptions
            {
                TrialPeriodDays = request.TrialDays > 0 ? request.TrialDays : null,

                // WHY the metadata goes HERE and not on the session: session metadata stays
                // on the session. It does not propagate to the subscription, the invoices
                // or the charges that follow. Those are the objects whose webhooks we will
                // actually be handling in Phase 3, and an invoice that cannot tell you
                // which plan it is for is an invoice you have to join your way back from.
                // Metadata set through SubscriptionData lands on the subscription itself.
                Metadata = new Dictionary<string, string>
                {
                    ["meterly_attempt_id"] = request.AttemptId.ToString(),
                    ["meterly_plan_key"] = request.PlanKey,
                },
            },
        };

        var requestOptions = new RequestOptions
        {
            // THE point of this step. Stripe stores the response against this key for 24
            // hours: a retry presenting the same key gets the ORIGINAL response replayed
            // rather than creating a second session. Because the key is derived from a row
            // committed before the first call, it survives a crash, a restart and a
            // redeploy — which is the only reason a retry after a lost response is safe.
            IdempotencyKey = request.IdempotencyKey,
        };

        var service = new SessionService(client);

        Session session;

        try
        {
            session = await service.CreateAsync(options, requestOptions, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up, usually because the customer closed the tab. Not a
            // payment failure and not ours to classify: let it propagate so the endpoint
            // can tell it apart from Stripe refusing us. Filtered on the token so a
            // TaskCanceledException caused by an HTTP timeout still reaches the classifier
            // below, where it is correctly transient.
            throw;
        }
        catch (Exception exception)
        {
            // Translated here, at the boundary, so no Stripe type reaches the web layer.
            // The original exception is kept as InnerException: the row gets the short
            // diagnosis, the logs get everything.
            var failure = StripeFailureClassifier.Classify(exception);

            logger.LogError(
                exception,
                "Creating a Checkout Session for attempt {AttemptId} failed ({Kind}): {Reason}",
                request.AttemptId,
                failure.Kind,
                failure.Reason);

            throw failure;
        }

        // Logged at Information with both ids, because this is the line that ties our row
        // to Stripe's object. During an incident it is the first thing anyone greps for.
        logger.LogInformation(
            "Created Stripe Checkout Session {SessionId} for attempt {AttemptId}.",
            session.Id,
            request.AttemptId);

        return new CheckoutSessionResult(session.Id, session.Url);
    }
}
