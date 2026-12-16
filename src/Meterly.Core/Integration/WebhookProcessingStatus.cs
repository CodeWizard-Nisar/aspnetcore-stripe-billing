namespace Meterly.Core.Integration;

/// <summary>Where an inbox row is in its processing lifecycle.</summary>
public enum WebhookProcessingStatus
{
    /// <summary>Received and stored; not yet picked up.</summary>
    Pending = 0,

    /// <summary>Claimed by a worker. Guards against two workers applying the same event.</summary>
    Processing = 1,

    /// <summary>Applied successfully. Terminal.</summary>
    Processed = 2,

    /// <summary>
    /// Deliberately not applied, and that is the correct outcome — an event type we do
    /// not handle, or one the ordering guard rejected as stale.
    /// </summary>
    /// <remarks>
    /// WHY this is distinct from Processed: "we applied it" and "we correctly chose not
    /// to apply it" look identical in the database if you collapse them, and the first
    /// question in any billing incident is "did we act on this event?". Keeping them
    /// apart means the admin webhook log can show *why* a row has no effect, rather
    /// than leaving an engineer to guess at 2am.
    /// </remarks>
    Skipped = 3,

    /// <summary>
    /// Failed repeatedly and given up on. Terminal until a human intervenes, and
    /// surfaced in admin — a dead letter nobody can see is just a deleted message.
    /// </summary>
    DeadLettered = 4,
}
