namespace Meterly.Core.Checkout;

/// <summary>
/// The lifecycle of a single attempt to buy something.
/// </summary>
/// <remarks>
/// WHY five states and not a bool: "did the customer buy it" throws away every answer
/// except yes. The interesting billing questions are about the other four — how many
/// people reached Stripe and never came back, how often our own calls to Stripe fail,
/// whether a particular plan fails more than the others.
///
/// WHY <see cref="Failed"/> and <see cref="Expired"/> are separate: Failed means something
/// went wrong on a path we were watching and we know what it was. Expired means Stripe
/// told us the session timed out unused. They look the same in a funnel chart and are
/// completely different bugs. Collapsing them means that when conversion drops you cannot
/// tell whether your payment integration broke or your pricing page got less persuasive.
///
/// Note what is NOT in this enum: "Abandoned". We never learn that a customer closed the
/// Stripe tab — no event arrives, by definition. Abandonment is therefore derived from
/// elapsed time against a Pending or SessionCreated row, not stored as a state. A state
/// that nothing can ever transition into is a lie in the schema.
/// </remarks>
public enum CheckoutAttemptStatus
{
    /// <summary>Row written, Stripe not yet called. The write-ahead state.</summary>
    Pending = 1,

    /// <summary>Stripe returned a Checkout Session. The customer is now off at Stripe.</summary>
    SessionCreated = 2,

    /// <summary>Stripe told us the session completed. The subscription is Stripe's job now.</summary>
    Completed = 3,

    /// <summary>We could not create the session, or Stripe reported the attempt failed.</summary>
    Failed = 4,

    /// <summary>Stripe expired the session before the customer finished with it.</summary>
    Expired = 5,
}
