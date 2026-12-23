using Meterly.Core.Integration;
using Microsoft.EntityFrameworkCore;

namespace Meterly.Tests.Web;

/// <summary>
/// Proves that the database, not the application, is what stops a duplicate event.
/// </summary>
public sealed class WebhookInboxIndexTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WebhookEvent Event(string stripeEventId) =>
        new(
            stripeEventId,
            "invoice.paid",
            """{ "id": "evt_x", "type": "invoice.paid" }""",
            eventCreatedAt: DateTimeOffset.UtcNow,
            receivedAt: DateTimeOffset.UtcNow,
            apiVersion: "2025-11-17.clover",
            isLiveMode: false);

    [Fact]
    public async Task A_second_row_with_the_same_event_id_is_refused_by_the_database()
    {
        using var database = new SqliteDatabase();

        await using (var context = database.CreateContext())
        {
            context.WebhookEvents.Add(Event("evt_duplicate"));
            await context.SaveChangesAsync(Ct);
        }

        await using (var context = database.CreateContext())
        {
            // A DIFFERENT entity with a different primary key, carrying the same Stripe event
            // id. Nothing in application code compares the two. The insert is simply refused.
            context.WebhookEvents.Add(Event("evt_duplicate"));

            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Ct));
        }

        await using (var verification = database.CreateContext())
        {
            Assert.Equal(1, await verification.WebhookEvents.CountAsync(Ct));
        }
    }

    [Fact]
    public async Task Two_different_event_ids_both_insert()
    {
        using var database = new SqliteDatabase();

        await using var context = database.CreateContext();

        context.WebhookEvents.Add(Event("evt_one"));
        context.WebhookEvents.Add(Event("evt_two"));

        await context.SaveChangesAsync(Ct);

        Assert.Equal(2, await context.WebhookEvents.CountAsync(Ct));
    }
}
