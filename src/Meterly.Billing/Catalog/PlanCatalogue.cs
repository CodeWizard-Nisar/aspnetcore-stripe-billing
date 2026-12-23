using System.Diagnostics.CodeAnalysis;
using Meterly.Core.Catalog;

namespace Meterly.Billing.Catalog;

/// <summary>
/// Maps a plan key the client may send to the Stripe price id the server will charge.
/// Bound from the "Plans" configuration section.
/// </summary>
/// <remarks>
/// NOT TO BE CONFUSED WITH <see cref="PlanCatalog"/> IN MeterLY.CORE. The two are halves
/// of one idea and the distinction is the whole architecture in miniature:
///
///   Meterly.Core.Catalog.PlanCatalog   — what the customer GETS. Quota, trial length,
///                                        overage rate, display price. Domain facts.
///   Meterly.Billing.Catalog.PlanCatalogue — where to BUY it. Stripe price ids. Deployment
///                                        configuration, different in every environment.
///
/// <see cref="Resolve"/> checks that the two agree, because a price id configured for a
/// plan the domain does not sell is a typo that would otherwise charge someone for
/// nothing.
///
/// WHY THIS INDIRECTION EXISTS AT ALL — the price-tampering attack:
///
/// The obvious checkout endpoint accepts what the browser sends: a price id, or worse an
/// amount. Both let the caller name the thing to be charged for, so the caller chooses
/// what they pay. `{"amount": 1}` buys Scale for a penny; `{"priceId": "price_free"}` does
/// the same more politely. The browser is not a trusted input device — it is a place where
/// an attacker runs your code against their data.
///
/// Sending an opaque PLAN KEY instead carries no money in it. The attacker can post any
/// key they like; only keys the server configured resolve, and each is bound to the price
/// the server chose. Tampering degrades from "pay what I want" to "pick from the menu".
///
/// Which is why <see cref="Resolve"/> has no fallback and no default. A default price for
/// an unrecognised key is exactly the loophole the indirection was built to close.
/// </remarks>
public sealed class PlanCatalogue
{
    public const string SectionName = "Plans";

    /// <summary>
    /// Plan key to Stripe price id, e.g. <c>"pro-monthly" -> "price_1Qx..."</c>.
    /// </summary>
    /// <remarks>
    /// WHY THE KEY SEPARATOR IS A HYPHEN AND NOT A COLON, which is the obvious choice and
    /// silently does not work:
    ///
    /// ASP.NET Core's configuration system uses ':' as its HIERARCHY separator. A JSON key
    /// written as "Pro:Monthly" is flattened to the config path "Plans:Prices:Pro:Monthly",
    /// so the binder sees a section "Pro" containing a child "Monthly" — not a dictionary
    /// entry whose key is the string "Pro:Monthly". The dictionary binds with a key of
    /// "Pro" and a value it cannot produce, and you get an empty or broken catalogue with
    /// no error.
    ///
    /// The same applies doubly to environment variables, where ':' is written '__' and the
    /// separator ambiguity gets worse. A hyphen is inert in both.
    ///
    /// OrdinalIgnoreCase because this value arrives from an HTTP request body and from
    /// hand-edited configuration; "Pro-Monthly" and "pro-monthly" must not be two things.
    /// </remarks>
    public Dictionary<string, string> Prices { get; init; } =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves a client-supplied plan key to something chargeable.
    /// </summary>
    /// <remarks>
    /// WHY THE RESULT DISTINGUISHES FOUR OUTCOMES rather than returning null: they are not
    /// the same event and they do not deserve the same HTTP status.
    ///
    ///   UnknownPlanKey      — the caller sent nonsense or is probing. 400. Their fault.
    ///   NotPurchasable      — a real plan that cannot be bought (Free has no card and no
    ///                         Stripe subscription at all). 400. Their fault, but a
    ///                         different mistake worth a different message.
    ///   PriceNotConfigured  — a plan the domain sells, with no price id in this
    ///                         environment's configuration. 503. OUR fault, and returning
    ///                         400 here would send an operator hunting through client code
    ///                         for a bug that is in appsettings.
    ///
    /// Collapsing these into "null" is how a deployment misconfiguration gets reported as
    /// a customer typing the wrong thing.
    /// </remarks>
    public PlanLookup Resolve(string? planKey)
    {
        if (string.IsNullOrWhiteSpace(planKey))
        {
            return PlanLookup.Unknown(planKey);
        }

        var trimmed = planKey.Trim();

        if (!TryParseKey(trimmed, out var key, out var interval))
        {
            return PlanLookup.Unknown(trimmed);
        }

        // Cross-check against the DOMAIN catalogue. A price id configured for a
        // (tier, interval) pair the domain does not sell means someone invented a plan in
        // appsettings — which would otherwise take a real payment for a plan that grants
        // nothing, because there is no Plan row to attach the subscription to.
        var definition = PlanCatalog.Definitions
            .FirstOrDefault(d => d.Key == key && d.Interval == interval);

        if (definition is null)
        {
            return PlanLookup.Unknown(trimmed);
        }

        if (!definition.RequiresPaymentMethod)
        {
            // Free. There is deliberately no Stripe subscription behind it (see
            // PlanCatalog's remarks on why a $0 subscription is a liability), so there is
            // nothing to check out. Signing up for Free is not a billing operation.
            return PlanLookup.NotPurchasable(trimmed);
        }

        if (!Prices.TryGetValue(trimmed, out var priceId) || string.IsNullOrWhiteSpace(priceId))
        {
            return PlanLookup.PriceNotConfigured(trimmed);
        }

        return PlanLookup.Ok(new CataloguePlan(trimmed, key, interval, priceId.Trim(), definition));
    }

    /// <summary>
    /// Resolves a Stripe price id back to the plan it belongs to.
    /// </summary>
    /// <remarks>
    /// WHY THIS EXISTS AT ALL: checkout goes one way — plan key in, price id out — but
    /// webhooks arrive the other way round. A `customer.subscription.created` event carries
    /// `items.data[0].price.id` and nothing else that identifies the plan, so the handler has
    /// to walk the mapping backwards to find which Plan row to attach the subscription to.
    ///
    /// WHY IT RETURNS NULL RATHER THAN THROWING, unlike Resolve: an unrecognised price id is
    /// not a caller's mistake. It means a subscription exists in Stripe on a price this
    /// deployment knows nothing about — someone created it in the dashboard, or a price was
    /// rotated and appsettings was not. That is real and the handler decides what to do about
    /// it, which differs by case: it cannot create a new subscription row without a plan, but
    /// it can perfectly well apply a status change to one that already exists.
    ///
    /// WHY IT SCANS INSTEAD OF USING A REVERSE DICTIONARY: Prices is keyed by plan key, and
    /// nothing stops two plan keys sharing a price id in a mistyped configuration. Building
    /// a reverse dictionary would throw on that duplicate at startup, taking the whole
    /// application down over a typo in a mapping that is only read on the webhook path. A
    /// scan over a handful of entries costs nothing and lets FindUnrecognisedKeys report the
    /// problem instead.
    ///
    /// Ordinal and case-SENSITIVE, unlike the plan-key lookup: a Stripe price id is an opaque
    /// provider identifier, not something a human types. Matching "PRICE_ABC" to "price_abc"
    /// would be inventing an equivalence Stripe never promised.
    /// </remarks>
    public CataloguePlan? ResolveByPriceId(string? priceId)
    {
        if (string.IsNullOrWhiteSpace(priceId))
        {
            return null;
        }

        var trimmed = priceId.Trim();

        foreach (var (planKey, configuredPriceId) in Prices)
        {
            if (!string.Equals(configuredPriceId?.Trim(), trimmed, StringComparison.Ordinal))
            {
                continue;
            }

            // Routed back through Resolve rather than constructed here, so a price id mapped
            // to a plan the domain does not sell — or to Free, which must never have a
            // subscription behind it — is rejected by exactly the same rules that reject it
            // at checkout. Two code paths that decide what is sellable is one too many.
            var lookup = Resolve(planKey);

            if (lookup.IsSuccess)
            {
                return lookup.Plan;
            }
        }

        return null;
    }

    /// <summary>
    /// Every plan the domain sells for money that has no price id configured here.
    /// Used at startup to warn loudly rather than discovering it at a customer's checkout.
    /// </summary>
    public IReadOnlyList<string> FindUnconfiguredPlans() =>
    [
        .. PlanCatalog.Definitions
            .Where(d => d.RequiresPaymentMethod)
            .Select(d => BuildKey(d.Key, d.Interval))
            .Where(k => !Prices.TryGetValue(k, out var v) || string.IsNullOrWhiteSpace(v))
    ];

    /// <summary>
    /// Price ids configured here that do not correspond to anything the domain sells —
    /// i.e. typos in appsettings. Also surfaced at startup.
    /// </summary>
    public IReadOnlyList<string> FindUnrecognisedKeys() =>
    [
        .. Prices.Keys.Where(k =>
            !TryParseKey(k, out var key, out var interval)
            || !PlanCatalog.Definitions.Any(d => d.Key == key && d.Interval == interval))
    ];

    /// <summary>The canonical key for a (tier, interval) pair, e.g. "pro-monthly".</summary>
    public static string BuildKey(PlanKey key, BillingInterval interval) =>
        $"{key}-{interval}".ToLowerInvariant();

    private static bool TryParseKey(string planKey, out PlanKey key, out BillingInterval interval)
    {
        key = default;
        interval = default;

        // Exactly two segments. WHY not Split(...).Length >= 2 with a lenient take: a
        // lenient parser accepts "pro-monthly-free" and resolves it to Pro monthly, which
        // means a probing caller can discover that near-misses work. Strict parsing keeps
        // the set of accepted inputs exactly as small as the configured set.
        var parts = planKey.Split('-', StringSplitOptions.TrimEntries);

        return parts.Length == 2
            && Enum.TryParse(parts[0], ignoreCase: true, out key)
            && Enum.TryParse(parts[1], ignoreCase: true, out interval)
            // Enum.TryParse happily parses "2" into PlanKey.Pro. That would let a caller
            // send numeric keys that bypass the configured-key spelling entirely, so
            // reject anything that is not a defined NAME.
            && Enum.IsDefined(key)
            && Enum.IsDefined(interval)
            && !char.IsDigit(parts[0][0])
            && !char.IsDigit(parts[1][0]);
    }
}

/// <summary>A plan key successfully resolved to a chargeable Stripe price.</summary>
/// <param name="PlanKeyText">The canonical key as configured, e.g. "pro-monthly".</param>
/// <param name="Key">The domain tier.</param>
/// <param name="Interval">Monthly or yearly.</param>
/// <param name="PriceId">The Stripe price id to charge. Never comes from the client.</param>
/// <param name="Definition">What the customer gets — quota, trial days, overage rate.</param>
public sealed record CataloguePlan(
    string PlanKeyText,
    PlanKey Key,
    BillingInterval Interval,
    string PriceId,
    PlanDefinition Definition);

/// <summary>Why a plan key did or did not resolve.</summary>
public enum PlanResolution
{
    Ok = 0,

    /// <summary>Not a key we sell. HTTP 400 — the caller's mistake.</summary>
    UnknownPlanKey = 1,

    /// <summary>A real plan, but not one you can check out (Free). HTTP 400.</summary>
    NotPurchasable = 2,

    /// <summary>We sell it; this environment has no price id for it. HTTP 503 — our mistake.</summary>
    PriceNotConfigured = 3,
}

/// <summary>The outcome of <see cref="PlanCatalogue.Resolve"/>.</summary>
public readonly record struct PlanLookup(
    PlanResolution Outcome,
    CataloguePlan? Plan,
    string? RequestedKey)
{
    [MemberNotNullWhen(true, nameof(Plan))]
    public bool IsSuccess => Outcome == PlanResolution.Ok && Plan is not null;

    /// <summary>True when the caller is at fault, so the response is a 4xx.</summary>
    public bool IsClientError =>
        Outcome is PlanResolution.UnknownPlanKey or PlanResolution.NotPurchasable;

    public static PlanLookup Ok(CataloguePlan plan) => new(PlanResolution.Ok, plan, plan.PlanKeyText);

    public static PlanLookup Unknown(string? requested) =>
        new(PlanResolution.UnknownPlanKey, null, requested);

    public static PlanLookup NotPurchasable(string requested) =>
        new(PlanResolution.NotPurchasable, null, requested);

    public static PlanLookup PriceNotConfigured(string requested) =>
        new(PlanResolution.PriceNotConfigured, null, requested);
}
