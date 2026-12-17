using System.Security.Claims;
using Meterly.Billing.Catalog;
using Meterly.Billing.Checkout;
using Meterly.Billing.Configuration;
using Meterly.Core.Checkout;
using Meterly.Infrastructure.Persistence;
using Meterly.Web.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Web.Endpoints;

/// <summary>
/// The request body for POST /billing/checkout.
/// </summary>
/// <remarks>
/// LOOK AT WHAT IS NOT HERE. No customerId. No priceId. No amount. No currency. No
/// trialDays. One field, and it is an opaque key.
///
/// Every field you add to this record is a decision you have handed to the caller. The
/// absent fields are the design: the customer comes from the signed cookie, the price
/// comes from server configuration, and the trial length comes from the domain catalogue.
/// A request body that cannot express "charge me $1 for Scale" does not need to be
/// validated against that attack.
/// </remarks>
/// <param name="PlanKey">A catalogue key such as "pro-monthly". Never a price id.</param>
public sealed record CheckoutRequest(string? PlanKey);

/// <summary>What the server tells the browser once a plan key has resolved.</summary>
/// <remarks>
/// Step 4 adds the real Stripe Checkout Session, at which point this gains a redirect URL.
///
/// Note that the price id is NOT returned. The browser has no use for it, and echoing
/// server-side identifiers back to a client that did not need them is how they end up in
/// a bug report, a screenshot or a support ticket.
///
/// The attempt id IS returned. WHY that is a different decision: it is ours, it is
/// meaningless to anyone who does not already own the row, and it is the reference a
/// customer can quote in a support ticket — "checkout 01a2838d failed" is a question we
/// can answer in one query. A support channel where customers can only say "it did not
/// work" is a support channel that cannot be debugged.
/// </remarks>
public sealed record CheckoutResponse(
    string PlanKey,
    string PlanName,
    long IncludedCalls,
    int TrialDays,
    string Status,
    Guid AttemptId,
    string RedirectUrl);

public static class CheckoutEndpoints
{
    public static IEndpointRouteBuilder MapCheckoutEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app
            .MapGroup("/billing")
            // RequireAuthorization on the GROUP, not on each endpoint.
            //
            // WHY that distinction is worth caring about: per-endpoint attributes are
            // opt-in, so the failure mode of forgetting one is an endpoint that is
            // publicly accessible — and nothing fails, no test breaks, it simply works for
            // everyone. On a group, the failure mode of adding a new billing endpoint is
            // that it is protected by default and you have to opt OUT deliberately.
            // Secure-by-default beats secure-by-remembering.
            .RequireAuthorization();

        group.MapPost("/checkout", StartCheckoutAsync)
            .WithName("StartCheckout")
            .WithSummary("Begins checkout for a plan. The caller sends a plan key and nothing else.");

        return app;
    }

    private static async Task<IResult> StartCheckoutAsync(
        [FromBody] CheckoutRequest request,
        ClaimsPrincipal user,
        PlanCatalogue catalogue,
        StripeOptions stripeOptions,
        ICheckoutSessionGateway gateway,
        MeterlyDbContext db,
        TimeProvider timeProvider,
        HttpRequest httpRequest,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger(typeof(CheckoutEndpoints));

        // ===== 1. Who is this? From the cookie. Never from the body. =====
        //
        // RequireAuthorization already guarantees an authenticated principal, so a null
        // here means the cookie is authenticated but carries no usable customer id —
        // a cookie issued by an older build, or one that survived a key rotation.
        var customerId = user.GetCustomerId();

        if (customerId is null)
        {
            logger.LogWarning(
                "Authenticated request to checkout with no usable {ClaimType} claim.",
                MeterlyClaims.CustomerId);

            return TypedResults.Unauthorized();
        }

        // Re-read the customer rather than trusting the cookie's copy of them.
        //
        // WHY, when the cookie is signed and therefore not forgeable: signed does not mean
        // CURRENT. The cookie lasts seven days. In that window the account can be deleted,
        // merged into another, or disabled for fraud, and the cookie keeps asserting an
        // identity that the database no longer agrees with. Taking payment details on
        // behalf of a deleted customer is a mess that is much easier to avoid than unwind.
        var customer = await db.Customers
            .FirstOrDefaultAsync(c => c.Id == customerId.Value, cancellationToken);

        if (customer is null)
        {
            logger.LogWarning(
                "Checkout for customer {CustomerId} whose row no longer exists; rejecting.",
                customerId);

            return TypedResults.Unauthorized();
        }

        // ===== 2. What are they buying? From the server's catalogue. =====
        var lookup = catalogue.Resolve(request.PlanKey);

        if (!lookup.IsSuccess)
        {
            return RejectLookup(lookup, customer.Id, logger);
        }

        var plan = lookup.Plan;

        // Checked BEFORE the attempt row is written: there is no value in recording an
        // intent we have no means of acting on. Same 503 as a missing price id, because it
        // is the same class of problem — the plan is real, and this deployment cannot sell
        // it. Note the guard is on presence of a key, not validity: an invalid or live key
        // stops the process at startup instead.
        if (!stripeOptions.IsConfigured)
        {
            logger.LogError(
                "Checkout blocked for plan {PlanKey}: no Stripe secret key is configured " +
                "in this environment.",
                plan.PlanKeyText);

            return TypedResults.Problem(
                title: "Payments are not available",
                detail: "Checkout is not configured in this environment. Please try again later.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        // Logged at Information because this is the start of a money-moving flow, and the
        // first question during any billing incident is "what did we think they asked
        // for?". Note the plan KEY is logged, never the price id or anything from the
        // cookie beyond the id.
        logger.LogInformation(
            "Checkout requested by customer {CustomerId} for plan {PlanKey}.",
            customer.Id,
            plan.PlanKeyText);

        // ===== 3. Write down what we are about to do, BEFORE doing it. =====
        //
        // Note the ordering, because it is the entire point of this step: the row is
        // committed before any call to Stripe. If the process dies between this SaveChanges
        // and Stripe's response, we are left with a Pending attempt and no session id —
        // which is a question we can answer later. Doing it the other way round leaves us
        // with a Checkout Session at Stripe that we have no record of, which is not.
        //
        // The price id is copied onto the row rather than referenced, so that a webhook
        // arriving days from now can be matched against what we actually sent, not against
        // whatever the configuration happens to say at that point.
        var attempt = new CheckoutAttempt(customer, plan.PlanKeyText, plan.PriceId);

        db.CheckoutAttempts.Add(attempt);

        // WHY the save is not wrapped in a try/catch here: a failure to write this row is a
        // database problem, not a billing problem, and the correct response to it is the
        // 500 that the framework already produces. Catching it would mean either
        // proceeding to Stripe without the record — defeating the entire purpose — or
        // reporting a billing-shaped error for a database outage. Step 5 adds handling for
        // Stripe failures, which are a genuinely different class of problem: there, the row
        // exists and has somewhere to record what went wrong.
        await db.SaveChangesAsync(cancellationToken);

        // Logged AFTER the commit, with the attempt id, so the log line is only ever
        // written for a row that actually exists. A log line referring to an id that was
        // rolled back is worse than no log line, because it sends you looking for a row
        // that was never there.
        logger.LogInformation(
            "Checkout attempt {AttemptId} created for customer {CustomerId}, plan {PlanKey}.",
            attempt.Id,
            customer.Id,
            plan.PlanKeyText);

        // ===== 4. Ask Stripe for a Checkout Session. =====
        var sessionRequest = new CheckoutSessionRequest(
            AttemptId: attempt.Id,
            StripeCustomerId: customer.StripeCustomerId,
            CustomerEmail: customer.Email,
            PriceId: plan.PriceId,
            PlanKey: plan.PlanKeyText,
            TrialDays: plan.Definition.TrialDays,
            SuccessUrl: BuildReturnUrl(httpRequest, "/billing/success", attempt.Id, includeSessionPlaceholder: true),
            CancelUrl: BuildReturnUrl(httpRequest, "/billing/cancel", attempt.Id, includeSessionPlaceholder: false),

            // Not generated here. Read off the row that was committed a moment ago, which
            // is the only reason a retry can present the same one.
            IdempotencyKey: attempt.IdempotencyKey);

        var session = await gateway.CreateAsync(sessionRequest, cancellationToken);

        // Record the outcome against the intent. Step 5 wraps the call above in failure
        // handling; this line is the success half of the same bookkeeping.
        attempt.MarkSessionCreated(session.SessionId, timeProvider.GetUtcNow());

        await db.SaveChangesAsync(cancellationToken);

        return TypedResults.Ok(new CheckoutResponse(
            plan.PlanKeyText,
            plan.Definition.Name,
            plan.Definition.IncludedCalls,
            plan.Definition.TrialDays,
            Status: "session_created",
            AttemptId: attempt.Id,
            RedirectUrl: session.RedirectUrl));
    }

    /// <summary>
    /// Builds the absolute URL Stripe sends the customer back to.
    /// </summary>
    /// <remarks>
    /// Stripe requires absolute URLs, so these are built from the incoming request rather
    /// than configured. That is fine here and would NOT be fine behind a load balancer or
    /// CDN without forwarded-headers middleware: the scheme and host would be the
    /// internal ones and the customer would be redirected somewhere unreachable. A real
    /// deployment configures a public base URL explicitly; this is a local-development
    /// shortcut and the comment is the warning attached to it.
    ///
    /// The attempt id is on both URLs so the pages have something to show and log. The
    /// success URL additionally carries Stripe's <c>{CHECKOUT_SESSION_ID}</c> placeholder,
    /// which Stripe substitutes on redirect.
    ///
    /// Neither page may grant anything on the strength of these values. The customer
    /// controls their own browser and can open the success URL directly, with any
    /// attempt id they like — and even an honest redirect only proves Stripe accepted the
    /// payment details, not that the payment cleared. The webhook is the only authority
    /// for that, which is why step 6's pages display a message and nothing more.
    /// </remarks>
    private static string BuildReturnUrl(
        HttpRequest request,
        string path,
        Guid attemptId,
        bool includeSessionPlaceholder)
    {
        var baseUrl = $"{request.Scheme}://{request.Host}{path}?attempt={attemptId}";

        // Not URL-encoded on purpose: Stripe matches this token literally and will not
        // substitute an encoded form.
        return includeSessionPlaceholder
            ? $"{baseUrl}&session_id={{CHECKOUT_SESSION_ID}}"
            : baseUrl;
    }

    /// <summary>
    /// Turns a failed lookup into the right HTTP status.
    /// </summary>
    /// <remarks>
    /// The mapping is the point of having four outcomes instead of null:
    ///
    ///   400 — you asked for something that does not exist, or that cannot be bought.
    ///   503 — it exists and we sell it, but THIS DEPLOYMENT cannot sell it right now.
    ///
    /// A 400 for the second case sends whoever is debugging into the client code looking
    /// for a bad request, when the fault is a missing line in appsettings. A 500 would be
    /// worse still: it suggests a crash and tells monitoring to page someone, when the
    /// correct response is "an operator needs to finish configuring this".
    ///
    /// Error messages name the plan key but never the configured price ids. Telling an
    /// anonymous caller which prices exist is a small leak with no upside.
    /// </remarks>
    private static IResult RejectLookup(PlanLookup lookup, Guid customerId, ILogger logger)
    {
        switch (lookup.Outcome)
        {
            case PlanResolution.NotPurchasable:
                return TypedResults.Problem(
                    title: "Plan is not available for checkout",
                    detail:
                        $"'{lookup.RequestedKey}' is a real plan but cannot be purchased. " +
                        "The Free plan needs no payment method and no subscription.",
                    statusCode: StatusCodes.Status400BadRequest);

            case PlanResolution.PriceNotConfigured:
                // Error, not Warning: the deployment is unable to take money. Somebody
                // should see this today.
                logger.LogError(
                    "Checkout blocked: plan {PlanKey} has no Stripe price id configured in " +
                    "this environment. Set Plans:Prices:{PlanKey}.",
                    lookup.RequestedKey,
                    lookup.RequestedKey);

                return TypedResults.Problem(
                    title: "Plan is temporarily unavailable",
                    detail: "This plan is not configured for purchase right now. Please try again later.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            default:
                // Logged at Information, not Warning: a bad plan key is usually a stale
                // bookmark or a hand-edited URL, not an attack, and warning on every one
                // of them trains people to ignore warnings. A spike is what matters, and
                // a spike is visible at Information.
                logger.LogInformation(
                    "Checkout rejected for customer {CustomerId}: unknown plan key {PlanKey}.",
                    customerId,
                    lookup.RequestedKey ?? "(none)");

                return TypedResults.Problem(
                    title: "Unknown plan",
                    detail: $"'{lookup.RequestedKey}' is not a plan Meterly sells.",
                    statusCode: StatusCodes.Status400BadRequest);
        }
    }
}
