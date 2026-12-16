# The domain model

Phase 1. Nine entities, one architectural rule, and two columns that nobody adds until
they have been burned.

## The problem this model is shaped around

Stripe is the system of record for subscriptions, invoices and charges. Meterly needs to
answer "can this customer make an API call right now?" thousands of times a second, and
"what did we charge them in March?" in a report.

The naive approach is to ask Stripe each time. That breaks four ways:

| | |
|---|---|
| **Latency** | a 200ms round-trip on every API call |
| **Rate limits** | Stripe throttles you long before you reach your own traffic ceiling |
| **Availability** | Stripe having a bad afternoon means *your* product is down |
| **Queryability** | you cannot `JOIN` against someone else's HTTP API |

So you keep a local replica. And the moment you do, the real engineering problem of
billing appears. It is not "how do I call Stripe". It is:

> **How do I keep a replica correct when updates arrive duplicated, out of order, and
> sometimes not at all?**

Every later phase of this project is a different answer to that one question.

## Two kinds of entity

The single most useful distinction in the model is between **facts we decided** and
**facts someone else reported to us**.

```
         WE OWN THIS                        STRIPE OWNS THIS
  ┌───────────────────────┐          ┌──────────────────────────────┐
  │ Customer (identity)   │          │ Subscription   : IExternallySynced
  │ Plan     (catalogue)  │          │ Invoice        : IExternallySynced
  │ UsageRecord           │          │ Payment        : IExternallySynced
  │ CreditPack (balance)  │          │                              │
  └───────────────────────┘          └──────────────────────────────┘
           │                                       │
    nobody can contradict            arrives as webhooks that are
    a fact we observed               duplicated, out of order, and
                                     occasionally lost
```

A `UsageRecord` is a fact we observed: a customer made an API call at a point in time.
Nobody can contradict it. A `Subscription` is not like that — Stripe owns it, and our row
is a cache of what Stripe last told us.

Entities in the right-hand column implement
[`IExternallySynced`](../src/Meterly.Core/Common/IExternallySynced.cs), which carries the
high-water mark described below.

## The boundary: no Stripe types in `Meterly.Core`

`src/Meterly.Core/Meterly.Core.csproj` has **zero** `PackageReference` elements. That
emptiness is the architectural statement.

**What the rule forbids:** `Stripe.Subscription` on an entity, in a method signature, or
anywhere Core can see it. A `Stripe.Subscription` is not a model, it is a wire DTO whose
shape is pinned to an API version you do not control. Fields move between API versions
(`current_period_end` migrated off the subscription onto its items), almost everything is
nullable because it depends on the object's state, and `ExpandableField<T>` members are
sometimes an id and sometimes a whole object depending on what you asked for. If that type
is your domain model, a Stripe API-version bump is a refactor of your business rules.

**What the rule allows:** storing the string `"sub_1OxYz..."`. An opaque external
identifier is a legitimate domain fact — "this subscription is the same thing as that one
over there". The SDK *type* is what stays out.

**The one surprising call:** there is no `StripePriceId` on `Plan`. Identity correlation is
a fact about our data; the provider's *pricing configuration* is not. Price ids live in
`Meterly.Billing`, driven by configuration, because they differ between every Stripe
account — yours, mine, and CI's.

The rule is enforced by
[`CoreBoundaryTests`](../tests/Meterly.Tests/Architecture/CoreBoundaryTests.cs), which
inspects compiled assembly references rather than grepping source. A convention that is
only written down survives exactly as long as the person who wrote it.

## `WebhookEvent` is an inbox, not a log

An audit log is written as a side effect of doing the work. **An inbox is written instead
of doing the work.**

### What breaks if you process inline

Stripe's webhook delivery has a timeout. If your endpoint has not responded by then, the
delivery is counted as failed and queued for retry with backoff for up to three days.

Now consider an inline handler that updates a subscription, writes an invoice, grants
access and sends an email. On a slow day that is over the timeout. Stripe records a failure
and retries — so your handler runs a second time, **concurrently with the first, which is
still running**, both doing the non-idempotent parts. Duplicate emails, duplicate credit
grants, deadlocks between the two transactions.

The vicious part: the work succeeded both times. Only the *response* was late. You cannot
fix that by asking for a longer timeout, because you do not control it. The only fix is to
make the response fast and unconditional, which means **the response cannot depend on the
work**.

Repeated delivery failures also eventually get the endpoint disabled, which is how teams
discover they have been silently dropping billing events for a week.

### The unique constraint *is* the idempotency mechanism

Not a distributed lock. Not a Redis `SETNX`. Not `SELECT` then `INSERT`, which races — two
concurrent deliveries both see no row, both insert, and the event is applied twice.

```sql
CREATE UNIQUE INDEX IX_WebhookEvents_StripeEventId ON WebhookEvents (StripeEventId);
```

The second `INSERT` fails with error 2601/2627, the endpoint catches that specific number,
and returns 200 — because a duplicate delivery is a *success* from Stripe's point of view:
we already have it.

### Why order is not guaranteed, and what to do about it

Stripe delivers events concurrently and carries no sequence number. A `subscription.updated`
created at 10:00:01 can arrive at 10:05 after a retry, long after one created at 10:00:04
arrived on time.

The failure this causes costs money. A trial converts: Stripe emits
`customer.subscription.updated` moving `trialing → active`. If a *retry* of an older
update carrying status `trialing` lands afterwards, a last-write-wins replica puts a paying
customer back on a trial. They get the product free until a human notices.

The defence is a high-water mark per entity — `LastSyncedEventAt`, from
`IExternallySynced`. We refuse to *apply* anything older than the newest event already
applied. The event is still **stored**; we never discard evidence. It is simply not
applied, and the inbox row is marked `Skipped` with the reason, which is a different
terminal state from `Processed` on purpose: the first question in any billing incident is
"did we act on this event?".

### The two columns people add too late

| Column | Why it is not obvious |
|---|---|
| `AttemptCount` | Counts times *we* tried to apply the event, not times Stripe tried to deliver it. A row with 7 attempts and a 200 already returned is **invisible to Stripe** — as far as they are concerned, delivery succeeded. Without this column, a handler that fails forever fails silently forever. |
| `LastSyncedEventAt` | Adding a watermark to a table with a million live subscription rows, after the fact, with no idea what the correct backfill value is, is genuinely unpleasant. |

`AttemptCount` increments on **claim**, not on failure: a worker killed mid-processing
(pod evicted, machine rebooted) never runs its failure path, and a counter that only moves
on a caught exception leaves such rows retrying forever at zero.

## `ReconciliationIssue`: why silent correction is dangerous

The nightly job finds a subscription that says `active` locally and `canceled` at Stripe.
The obvious move is to fix it. **Do not.** Three reasons, worst last:

1. **You have destroyed the evidence.** The mismatch existed because something is broken.
   Silent correction fixes the symptom and erases the only signal that the cause exists.
2. **You do not know which side is wrong.** "Stripe is the source of truth" holds for
   subscription status and fails for usage you have recorded but not yet reported. Worse,
   the local row may be *newer* — a webhook you will process in thirty seconds may be the
   correct state, and the job has just overwritten it. Now the real event arrives and the
   row flips back. Flapping, with side effects on every flip.
3. **Corrections have side effects nobody approved.** Flipping to `canceled` revokes
   access. A nightly job doing that unattended, in bulk, with no record, is how you wake up
   to two hundred customers locked out because the job ran during a Stripe API incident and
   read nulls. A job that writes rows cannot cause that outage; a self-healing one can.

So the job's output is a row: what we think, what they think, when we noticed. A human
decides.

## Money

Integer minor units (`long`), never `decimal` dollars and absolutely never `double`.

- It is what Stripe uses — $29.00 is `2900`. Converting at the boundary adds a rounding
  decision to every call.
- Overage at $0.001/call is a **tenth of a cent**, which is not representable in minor
  units at all. Hence `OveragePricePerCallMicros`: micros are millionths of a major unit,
  so $0.001 is `1000`. One minor unit is 10,000 micros.
- The conversion to a chargeable amount happens **once**, on the summed total at period
  end. 60,000 calls each rounded to zero cents individually is a $0.00 bill when the
  correct answer is $10.00.

## Schema notes worth knowing

**Filtered unique indexes.** `StripeCustomerId` is null for every Free-tier customer, and
SQL Server treats NULLs as *equal* for uniqueness. A plain unique index would permit
exactly one customer without a Stripe id and reject the rest — everything works until the
second free signup. `WHERE [StripeCustomerId] IS NOT NULL` gives "unique among those that
have one", which is what we mean.

**Half-open billing periods.** `[Start, End)`. A call at exactly the boundary instant
belongs to the later period and only the later period. With inclusive ends it is billed
twice, and because Stripe's boundaries land on whole seconds, that is not an edge case —
it is every customer whose cycle rolls over while they are making requests.

**`OccurredAt` vs `CreatedAt` on usage.** Usage is attributed to a period by when it
*happened*, not when the row was written. A batch from 23:59 on the last day of the cycle,
written at 00:02 after queue lag, belongs to the old period.

**No cascade deletes.** Deleting a customer must not silently delete their billing history.
The FK refuses, forcing a deliberate decision about financial records.

**Enums as strings.** `WHERE Status = 'PastDue'` has to work for a support engineer at 2am,
and reordering an enum member must not silently remap historical rows.

**`rowversion` on replicas, not on usage.** Two workers can apply two events for one
subscription concurrently; without a concurrency token the second save silently discards
the first. `UsageRecords` is append-only and will hold millions of rows where the others
hold thousands, so it does not pay for a guarantee it does not need.

## What is deliberately unfinished

Three pieces are marked `// TODO(nisar)` with a hint, and the skipped tests are their spec:

| Piece | The decision it forces |
|---|---|
| `Money.Add` / `Subtract` | What happens when currencies differ — and what zero means |
| `QuotaCalculator.Calculate` | Whether plan allowance or credits are consumed first, and where overage rounds |
| `CreditPack.Consume` | Why time is a parameter, and what an expired pack does |
| `Subscription.ShouldApply` | The equal-timestamp case in the ordering guard |

None of them is boilerplate; each is a place where two answers compile and only one is
right.
