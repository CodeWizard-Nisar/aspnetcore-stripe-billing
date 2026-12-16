using Meterly.Core.Integration;

namespace Meterly.Tests.Domain;

public class ReconciliationIssueTests
{
    private static readonly DateTimeOffset Night1 = new(2027, 1, 10, 2, 0, 0, TimeSpan.Zero);

    private static ReconciliationIssue StatusMismatch() => new(
        ReconciliationIssueType.StatusMismatch,
        ReconciliationSeverity.Critical,
        entityType: "Subscription",
        localEntityId: Guid.Parse("01930000-0000-7000-8000-000000000001"),
        providerObjectId: "sub_123",
        description: "Local status disagrees with Stripe.",
        localValue: "Active",
        providerValue: "Canceled",
        detectedAt: Night1);

    [Fact]
    public void An_issue_records_both_sides_and_corrects_neither()
    {
        // The whole point of the table. The job's output is a record of disagreement, not
        // a repair: silently correcting destroys the evidence that whatever caused the
        // mismatch still exists, and may itself be the thing that is wrong.
        var issue = StatusMismatch();

        Assert.Equal("Active", issue.LocalValue);
        Assert.Equal("Canceled", issue.ProviderValue);
        Assert.False(issue.IsResolved);
        Assert.Equal(1, issue.OccurrenceCount);
    }

    [Fact]
    public void Seeing_it_again_updates_the_same_row_rather_than_adding_another()
    {
        // 30 nights of an unresolved mismatch must not be 30 rows — the admin list
        // becomes unreadable exactly when it matters most. The occurrence count is also
        // what separates a transient blip from genuine rot.
        var issue = StatusMismatch();

        issue.Observe(Night1.AddDays(1), "Active", "Canceled");
        issue.Observe(Night1.AddDays(2), "Active", "Unpaid");

        Assert.Equal(3, issue.OccurrenceCount);
        Assert.Equal(Night1.AddDays(2), issue.LastSeenAt);
        Assert.Equal(Night1, issue.DetectedAt);

        // The values track the latest observation; the fingerprint deliberately does not
        // include them, so a mismatch that changes shape stays one issue.
        Assert.Equal("Unpaid", issue.ProviderValue);
    }

    [Fact]
    public void The_fingerprint_ignores_the_values()
    {
        var issue = StatusMismatch();
        var before = issue.Fingerprint;

        issue.Observe(Night1.AddDays(1), "PastDue", "Unpaid");

        Assert.Equal(before, issue.Fingerprint);
    }

    [Fact]
    public void Resolving_requires_a_note()
    {
        // Free text, and mandatory. "Who decided this was fine, and what did they do?" is
        // the question an auditor asks, and an empty resolution is indistinguishable from
        // someone clearing the list to make the dashboard green.
        var issue = StatusMismatch();

        Assert.ThrowsAny<ArgumentException>(() => issue.Resolve(Night1.AddDays(1), ""));

        issue.Resolve(Night1.AddDays(1), "Webhook replayed; local row now matches Stripe.");

        Assert.True(issue.IsResolved);
        Assert.Equal(Night1.AddDays(1), issue.ResolvedAt);
    }
}
