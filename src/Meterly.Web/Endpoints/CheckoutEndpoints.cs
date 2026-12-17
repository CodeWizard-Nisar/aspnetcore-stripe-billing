using System.Security.Claims;
using Meterly.Billing.Catalog;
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
/// Step 2 returns the resolved plan only. Steps 3 and 4 add the CheckoutAttempt row and
/// the real Stripe Checkout Session, at which point this gains a redirect URL.
///
/// Note that the price id is NOT returned. The browser has no use for it, and echoing
/// server-side identifiers back to a client that did not need them is how they end up in
/// a bug report, a screenshot or a support ticket.
/// </remarks>
public sealed record CheckoutResponse(
    string PlanKey,
    string PlanName,
    long IncludedCalls,
    int TrialDays,
    string Status);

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
        MeterlyDbContext db,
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

        // Logged at Information because this is the start of a money-moving flow, and the
        // first question during any billing incident is "what did we think they asked
        // for?". Note the plan KEY is logged, never the price id or anything from the
        // cookie beyond the id.
        logger.LogInformation(
            "Checkout requested by customer {CustomerId} for plan {PlanKey}.",
            customer.Id,
            plan.PlanKeyText);

        // Steps 3 and 4 insert a CheckoutAttempt row and create the Stripe Checkout
        // Session here. Until then the endpoint proves only the parts that matter most:
        // identity came from the cookie, and the price came from the server.
        return TypedResults.Ok(new CheckoutResponse(
            plan.PlanKeyText,
            plan.Definition.Name,
            plan.Definition.IncludedCalls,
            plan.Definition.TrialDays,
            Status: "resolved"));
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
