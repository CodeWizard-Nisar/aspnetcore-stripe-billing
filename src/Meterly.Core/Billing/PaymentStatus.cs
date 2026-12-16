namespace Meterly.Core.Billing;

/// <summary>Mirrors the provider's PaymentIntent lifecycle.</summary>
/// <remarks>
/// WHY this is not just Succeeded/Failed: <see cref="RequiresAction"/> is the whole of
/// Phase 4's 3DS work. A payment in that state has neither succeeded nor failed — the
/// bank has demanded the cardholder authenticate, and the money is in limbo until they
/// do. Treating it as a failure sends a dunning email to someone who is mid-challenge;
/// treating it as a success grants access for a payment that may never land.
/// </remarks>
public enum PaymentStatus
{
    Pending = 0,

    /// <summary>Awaiting 3-D Secure or another customer authentication step.</summary>
    RequiresAction = 1,

    /// <summary>Authorised but not captured. Money reserved, not taken.</summary>
    RequiresCapture = 2,

    Processing = 3,

    Succeeded = 4,

    Failed = 5,

    Canceled = 6,
}
