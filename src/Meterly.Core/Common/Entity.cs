namespace Meterly.Core.Common;

/// <summary>
/// Base type for every persisted entity in Meterly.
/// </summary>
public abstract class Entity
{
    /// <summary>
    /// WHY a GUID rather than an identity int: billing rows get created by webhook
    /// handlers, background jobs and the web app concurrently, and we frequently need
    /// to know a row's identity *before* it reaches the database (for example to build
    /// a deterministic idempotency key, see Phase 2). An identity int is only knowable
    /// after INSERT.
    ///
    /// WHY version 7 specifically: a random (v4) GUID as a clustered primary key
    /// scatters inserts across the whole B-tree, fragmenting the index and bloating
    /// the buffer pool. A v7 GUID is timestamp-prefixed, so it sorts roughly in
    /// creation order and inserts land at the end of the index like an int would.
    /// .NET 9 added Guid.CreateVersion7(); before that everyone hand-rolled this.
    /// </summary>
    public Guid Id { get; protected set; } = Guid.CreateVersion7();

    /// <summary>When this row was first written, in UTC. Set once, never updated.</summary>
    public DateTimeOffset CreatedAt { get; protected set; }

    /// <summary>When this row was last modified, in UTC.</summary>
    public DateTimeOffset UpdatedAt { get; protected set; }

    /// <summary>
    /// Optimistic concurrency token, mapped to a SQL Server <c>rowversion</c>.
    /// </summary>
    /// <remarks>
    /// WHY a billing replica needs one: two webhook events for the same subscription can
    /// be picked up by two workers at the same moment. Both load the row, both compute a
    /// new state from their own event, both save — and the second save silently discards
    /// the first. With a concurrency token the second save throws instead, the event goes
    /// back to Pending, and the retry re-reads the row the first worker wrote. Losing an
    /// update here is not a stale cache entry, it is a subscription stuck in the wrong
    /// state and a customer with the wrong access.
    ///
    /// It is <c>byte[]</c>, a BCL type, so it still carries no dependency on EF Core —
    /// the mapping to <c>rowversion</c> is declared in Meterly.Infrastructure.
    /// </remarks>
    public byte[]? RowVersion { get; protected set; }

    /// <summary>
    /// Called by the persistence layer's SaveChanges interceptor. WHY the clock is a
    /// parameter rather than DateTimeOffset.UtcNow read inline: Phase 4 drives this
    /// whole system off a Stripe Test Clock, where "now" is a value we control. Code
    /// that reads the ambient wall clock cannot be fast-forwarded, and cannot be
    /// tested without sleeping.
    /// </summary>
    public void Touch(DateTimeOffset now)
    {
        if (CreatedAt == default)
        {
            CreatedAt = now;
        }

        UpdatedAt = now;
    }
}
