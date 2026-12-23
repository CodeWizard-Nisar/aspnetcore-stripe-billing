using System.Globalization;

namespace Meterly.Tests.Billing;

/// <summary>
/// Builds Stripe event payloads shaped like the real thing.
/// </summary>
/// <remarks>
/// WHY HAND-WRITTEN JSON RATHER THAN SERIALISING A Stripe.Subscription OBJECT: serialising the
/// SDK's own model and then deserialising it proves only that the SDK round-trips, which it
/// does. What needs proving is that the handler copes with the JSON STRIPE ACTUALLY SENDS —
/// including the parts the SDK's model does not make obvious, like `current_period_end` living
/// on an item rather than on the subscription. Writing the payload by hand is the only version
/// of this test that can be wrong in the same way production is wrong.
///
/// THE ENVELOPE FIELDS ARE LOAD-BEARING. `"object": "event"` is what EventUtility.ParseEvent
/// requires before it will look at the body at all, and `data.object.object` is what tells it
/// which type to deserialise into. Omit the inner one and `data.object` arrives as null, which
/// looks exactly like a handler registered for the wrong event type.
///
/// These payloads are trimmed: Stripe sends many more fields, and the ones left out are the
/// ones no Meterly code reads. Anything a handler touches is here.
/// </remarks>
public static class StripePayloads
{
    public const string ProMonthlyPriceId = "price_test_pro_monthly";
    public const string ScaleMonthlyPriceId = "price_test_scale_monthly";

    /// <summary>A <c>customer.subscription.*</c> payload.</summary>
    public static string Subscription(
        string eventId,
        string eventType,
        string subscriptionId,
        string customerId,
        string status,
        DateTimeOffset eventCreatedAt,
        DateTimeOffset? periodStart = null,
        DateTimeOffset? periodEnd = null,
        DateTimeOffset? trialEnd = null,
        bool cancelAtPeriodEnd = false,
        DateTimeOffset? canceledAt = null,
        DateTimeOffset? endedAt = null,
        string priceId = ProMonthlyPriceId,
        Guid? attemptId = null,
        bool includeItems = true)
    {
        var metadata = attemptId is { } id
            ? $$"""{"meterly_attempt_id": "{{id}}", "meterly_plan_key": "pro-monthly"}"""
            : "{}";

        // Stripe sends the items list even for a single-price subscription, as a paginated
        // sub-list. includeItems: false models the shape a subscription with no items takes,
        // which the mapper must survive rather than dereference its way through.
        //
        // AN ITEM'S PERIOD IS NEVER NULL. Stripe.net types SubscriptionItem.CurrentPeriodStart
        // as a non-nullable DateTime, so a null in this position does not deserialise into a
        // null period — it throws while parsing. Which means the nullable period columns on
        // the local entity are reached by a subscription with no ITEMS, not by an item with no
        // period. Found by writing a payload with nulls here and watching it fail.
        var items = includeItems
            ? $$"""
              {
                "object": "list",
                "has_more": false,
                "url": "/v1/subscription_items?subscription={{subscriptionId}}",
                "data": [
                  {
                    "id": "si_test_1",
                    "object": "subscription_item",
                    "subscription": "{{subscriptionId}}",
                    "quantity": 1,
                    "current_period_start": {{Unix(periodStart)}},
                    "current_period_end": {{Unix(periodEnd)}},
                    "price": {
                      "id": "{{priceId}}",
                      "object": "price",
                      "active": true,
                      "currency": "usd"
                    }
                  }
                ]
              }
              """
            : """{"object": "list", "has_more": false, "data": []}""";

        return $$"""
          {
            "id": "{{eventId}}",
            "object": "event",
            "api_version": "2025-10-29.clover",
            "created": {{eventCreatedAt.ToUnixTimeSeconds()}},
            "livemode": false,
            "type": "{{eventType}}",
            "data": {
              "object": {
                "id": "{{subscriptionId}}",
                "object": "subscription",
                "customer": "{{customerId}}",
                "status": "{{status}}",
                "cancel_at_period_end": {{(cancelAtPeriodEnd ? "true" : "false")}},
                "canceled_at": {{Unix(canceledAt)}},
                "ended_at": {{Unix(endedAt)}},
                "trial_end": {{Unix(trialEnd)}},
                "currency": "usd",
                "metadata": {{metadata}},
                "items": {{items}}
              }
            }
          }
          """;
    }

    /// <summary>A <c>checkout.session.*</c> payload.</summary>
    public static string CheckoutSession(
        string eventId,
        string eventType,
        string sessionId,
        DateTimeOffset eventCreatedAt,
        string? clientReferenceId,
        string? customerId = "cus_test_1",
        string? subscriptionId = "sub_test_1",
        string mode = "subscription",
        string status = "complete",
        string paymentStatus = "paid")
    {
        return $$"""
          {
            "id": "{{eventId}}",
            "object": "event",
            "api_version": "2025-10-29.clover",
            "created": {{eventCreatedAt.ToUnixTimeSeconds()}},
            "livemode": false,
            "type": "{{eventType}}",
            "data": {
              "object": {
                "id": "{{sessionId}}",
                "object": "checkout.session",
                "mode": "{{mode}}",
                "status": "{{status}}",
                "payment_status": "{{paymentStatus}}",
                "client_reference_id": {{Json(clientReferenceId)}},
                "customer": {{Json(customerId)}},
                "subscription": {{Json(subscriptionId)}},
                "currency": "usd",
                "metadata": {}
              }
            }
          }
          """;
    }

    private static string Unix(DateTimeOffset? value) =>
        value is { } instant
            ? instant.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)
            : "null";

    private static string Json(string? value) =>
        value is null ? "null" : $"\"{value}\"";
}
