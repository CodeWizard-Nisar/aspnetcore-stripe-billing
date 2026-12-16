namespace Meterly.Core.Billing;

/// <summary>Mirrors the provider's invoice lifecycle.</summary>
public enum InvoiceStatus
{
    /// <summary>Being assembled; line items can still be added. Not yet owed.</summary>
    Draft = 0,

    /// <summary>Finalised and owed. Amounts are now immutable.</summary>
    Open = 1,

    Paid = 2,

    /// <summary>Written off as not collectable. Still a real financial record.</summary>
    Uncollectible = 3,

    /// <summary>
    /// Cancelled before payment. WHY this is distinct from deleting the row: a voided
    /// invoice still consumed an invoice number, and the audit trail must show that a
    /// bill was issued and then withdrawn. Finance cannot reconcile gaps in a sequence.
    /// </summary>
    Void = 4,
}
