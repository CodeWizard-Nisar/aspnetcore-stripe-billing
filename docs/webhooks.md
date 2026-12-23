# Webhooks

How Meterly receives Stripe events, why it is built this way, and how to run it against a
real test-mode account on your own machine.

Everything here is **test mode**. The application refuses to start on a live key.

---

## 1. The problem

A webhook endpoint is a public URL that a company you do not control calls whenever something
happens. That sentence contains every difficulty:

- **Public.** Anyone can POST to it. There is no session and no logged-in user.
- **Does not control.** You cannot ask Stripe to slow down, retry differently, or deliver in
  order.
- **Whenever.** Possibly while you are deploying, or while your database is failing over.

And the delivery guarantees are weaker than people assume:

| What you might assume | What is actually true |
|---|---|
| Each event arrives once | **At least once.** Stripe retries any non-2xx for ~3 days |
| Events arrive in order | **No ordering guarantee.** Delivery is concurrent |
| Every event arrives | Not if your endpoint was down past the retry window |
| The caller is authenticated | There is no caller identity. Only a **signature over the body** |

The naive endpoint — parse the JSON, update the database, return 200 — is wrong in four
separate ways at once, and each one costs money in a different direction.

---

## 2. The shape

Meterly splits webhook handling into two halves that meet at a table.

```
Stripe ──POST──▶ /webhooks/stripe ──▶ [ WebhookEvents ]  ◀──▶ Meterly.Jobs
                  (Meterly.Web)         inbox table          (the processor)

                 verify signature      unique index on       claim, route,
                 store ONE row         stripe_event_id       apply, retry
                 return 200 fast                             dead-letter
```

**The endpoint's only job is to not lose the event.** It verifies, it stores one row, it
answers 200. It applies nothing.

**The processor's job is to mean something by it.** A separate process claims rows, routes
them to a handler, and records the outcome.

Why they are separate is the whole design:

- Stripe's delivery attempt has a timeout. Applying business logic inline means the slowest
  handler decides whether Stripe thinks your endpoint is healthy.
- A handler that fails should be retried on *your* schedule, with *your* backoff, not by
  being rude to Stripe until it gives up and disables the endpoint.
- The work is bursty. Run it in the web process and it competes with request threads.

---

## 3. The four defences, in the order a request meets them

### 3.1 Signature verification — over the raw bytes

The `Stripe-Signature` header is an HMAC-SHA256 over the literal string
`"{timestamp}.{body}"`, keyed with your endpoint's signing secret.

Two consequences do all the work:

**The signature authenticates the MESSAGE, not the caller.** It proves whoever produced this
body held the secret. There is no identity, no session, nothing to look up.

**The timestamp is inside the signed string.** So a captured (body, signature) pair is not
valid forever — the tolerance window (300s here) bounds how long a replay is accepted.
Widening the tolerance to paper over a wrong server clock widens the replay window by exactly
the same amount; fix the clock.

> **The single most common day-one failure:** binding the body to a `[FromBody]` parameter.
> The framework then parses the stream before your code runs, and anything you re-serialise
> has different key order, whitespace or number formatting. The HMAC covers the **original
> bytes**, so it will never match again, and the error message says only "signature
> verification failed" — which sends people hunting for a wrong secret.
>
> Meterly reads the body as raw bytes and decodes it with a **strict** UTF-8 decoder. The
> default decoder silently replaces invalid bytes with `U+FFFD`, altering the very bytes the
> signature covered; throwing instead turns a mysterious security failure into an honest 400.

### 3.2 Status codes are a conversation about retries

| Code | What Meterly means | What Stripe does |
|---|---|---|
| `200` | Stored. Mine now. | Done |
| `400` | Not provably from you | Does not retry |
| `413` | Body over 1 MB | Does not retry |
| `503` | **We** are broken (no secret configured) | Retries, with backoff |
| `500` | Could not store it | Retries |

The rule with teeth: **never 200 for a failure.** Returning 200 when the secret is missing
turns a rotated secret into three days of silently discarded events — with no row, no log and
no alert, because from Stripe's side everything succeeded.

### 3.3 The unique index is the exactly-once mechanism

```
CREATE UNIQUE INDEX IX_WebhookEvents_StripeEventId ON WebhookEvents (StripeEventId);
```

Not a `SELECT` first, then an `INSERT`. Two concurrent redeliveries both see nothing and both
insert; the database is the only thing that can arbitrate. Meterly attempts the insert, and
on failure asks whether the event is nonetheless on file — **after** the database has already
decided. The `SELECT` interprets the outcome; it does not make the decision.

> **The distinction worth holding on to:** the signature stops forgeries and replays. The
> unique index stops *honest duplicates* — Stripe's own retries, which carry a fresh timestamp
> and a perfectly valid signature and **must** be let through the door. Neither mechanism
> substitutes for the other.

### 3.4 The high-water mark stops stale events

Every event carries a `created` timestamp. Each replica row remembers the newest one applied
to it and refuses anything older.

The scenario it exists for: a trial converts, so `customer.subscription.updated`
(`trialing → active`) is applied. Then Stripe **retries an older delivery** of
`customer.subscription.updated`, which still says `trialing`. Last-write-wins puts a paying
customer back on a trial, and they use the product free until a human notices.

The event is still stored — evidence is never discarded. It is simply not *applied*.

**Equal timestamps are accepted**, and that is a decision rather than an oversight. `created`
is second-granularity, so a trial conversion emits `customer.subscription.updated` and
`invoice.paid` in the *same second*; rejecting equal would drop one of them permanently, with
nothing to correct it and nothing to log. The opposite risk — re-applying a redelivery — is
covered twice over: a redelivery never reaches the processor at all, and what gets applied is
a **snapshot** rather than a delta, so applying it twice lands in the same state. That second
point is pinned by a test, because the reasoning stops holding the day the guard protects an
increment.

---

## 4. The processor

```
pick due rows  ──▶  claim  ──▶  load  ──▶  handle  ──▶  record outcome
  Pending &         UPDATE ...            registry      Processed /
  NextAttemptAt     WHERE Status =        routes by     Skipped /
  <= now            'Pending'             event type    Failed + retry
  ORDER BY
  EventCreatedAt
```

**The claim is a single status-guarded UPDATE.** Its value is the row count: zero means
another worker won, which is normal and not an error. Load the row first and the decision is
already stale by the time it is written.

**The attempt count increments on CLAIM, not on failure.** A worker killed mid-flight still
consumes budget, so an event that reliably kills its worker runs out of attempts instead of
looping forever.

**Each event gets its own scope and its own unit of work.** Share one across a batch and a
failure on the third row leaves the change tracker holding partial state for the first two.

**Backoff is exponential with equal jitter**, 30s doubling to a 1-hour cap, 8 attempts. The
jitter is not decoration: handlers fail in groups when something downstream breaks, and a pure
exponential schedule makes every one of them due at the same instant — turning a retry into a
synchronised wave against a service that is already struggling.

**A stalled-row sweep** returns rows abandoned by dead workers to `Pending`, **without**
resetting the attempt count. Without it, a worker that dies leaves a row in `Processing`
forever: invisible to the queue query, never retried, never dead-lettered.

### Outcomes, and what each one means

| Outcome | Terminal? | Means |
|---|---|---|
| `Processed` | yes | A handler applied it |
| `Skipped` | yes | Deliberately not applied — no handler, stale, or not ours. Reason recorded |
| `Pending` + `NextAttemptAt` | no | Failed; will retry |
| `DeadLettered` | yes, until requeued | Out of attempts. Needs a human |

> **What the inbox does and does not give you:** it turns at-least-once *delivery* into
> at-least-once *processing* — **not** exactly-once. A worker can die after the handler's work
> commits and before the row is marked `Processed`. Idempotency inside the handler is what
> closes that gap, and nothing else will.

---

## 5. Handlers

One handler owns an event type; the registry throws at construction if two claim the same one.
Silently taking the last registration produces a handler that never runs while its author is
certain it is live.

A handler may own *several* event types when the work is identical for all of them — the
subscription handler owns created, updated and deleted, because all three carry the same
object. The line: the moment a handler needs `if (eventType == ...)` to decide what to do, it
is two handlers sharing a file.

**Handlers signal failure by throwing.** A returned failure is easy to forget to check, and
the cost of forgetting is an event marked `Processed` that was never applied.

| Event | Handler | What it does |
|---|---|---|
| `checkout.session.completed` | `CheckoutSessionCompletedHandler` | Completes the attempt, links the Stripe customer id |
| `checkout.session.expired` | `CheckoutSessionExpiredHandler` | Expires the attempt — unless it is already completed |
| `customer.subscription.created` | `SubscriptionLifecycleHandler` | Creates the local replica |
| `customer.subscription.updated` | `SubscriptionLifecycleHandler` | Applies the snapshot; changes plan on upgrade |
| `customer.subscription.deleted` | `SubscriptionLifecycleHandler` | Records the cancellation. **Keeps the row** |

### Two things that are easy to get wrong here

**The completed handler does not create the subscription.** A session carries a subscription
*id* — a string — not the object. Building a row from it means guessing status and periods, or
making a synchronous API call from inside a webhook handler. `customer.subscription.created`
carries the whole object and owns that job.

**A subscription event can arrive before the checkout event.** At that moment the customer has
no `StripeCustomerId`, so the obvious lookup finds nothing. The handler finds its owner
through the checkout attempt id written into subscription metadata, and falls back to the
provider customer id for subscriptions created outside a Meterly checkout. Either event links
the customer on its way through.

### Skip or retry is a question about whose fault it is

| Situation | Outcome | Why |
|---|---|---|
| No handler for the event type | Skipped | A retry of something we will never handle is an infinite loop |
| Subscription for an unknown customer | Skipped | The attempt row is committed *before* Stripe is called, so a missing one means the event is another deployment's — routine when two people point a listener at one test account |
| Price not in configuration, **new** subscription | Retry → dead-letter | **Our** misconfiguration. Must stay visible and requeueable |
| Price not in configuration, **existing** subscription | Applied, with a warning | A cancellation must be recorded even if the price was rotated out of config. Reconciliation flags the mismatch |
| Unknown subscription status | Retry → dead-letter | Names the status, so the fix is obvious from the log alone |
| Payload will not deserialise | Retry → dead-letter | Most likely an SDK version skew — fixed by a deploy, after which the kept bytes can be requeued |

---

## 6. Running it locally against real test-mode events

This is the part that has never been proved by a unit test. The payloads in the test suite are
hand-written to Stripe's documented shape; they are not payloads Stripe sent.

### 6.1 What you need running

**Three things, and missing the second is the classic mistake:**

```bash
docker compose up -d sqlserver
```

```bash
dotnet run --project src/Meterly.Web
```

```bash
dotnet run --project src/Meterly.Jobs
```

> `Meterly.Web` **receives and stores**. `Meterly.Jobs` **applies**. Run only the web app and
> every event is accepted with a 200 and sits in the inbox as `Pending` forever — which looks
> exactly like success from Stripe's dashboard.

Both processes share one user-secrets store, so a key set once serves both.

### 6.2 Create the prices

In the Stripe **test mode** dashboard, create a product and a recurring price for each plan,
then record the price ids:

```bash
dotnet user-secrets set "Plans:Prices:pro-monthly" "price_..." --project src/Meterly.Web
```

```bash
dotnet user-secrets set "Plans:Prices:scale-monthly" "price_..." --project src/Meterly.Web
```

Both processes print, at startup, exactly which plans have no price configured. Read that line
before anything else — in the worker a missing mapping has no other symptom until events start
dead-lettering.

### 6.3 Forward events to your machine

```bash
stripe login
```

```bash
stripe listen --forward-to https://localhost:5001/webhooks/stripe
```

`stripe listen` prints a signing secret on startup:

```
> Ready! Your webhook signing secret is whsec_1a2b3c...
```

> **This secret is the CLI's own, and it is not the same as the one on a dashboard endpoint.**
> It is also regenerated per `stripe listen` session in some versions. If verification starts
> failing with a 400 after a restart, this is the first thing to check — and it is the
> single most common reason a working setup stops working.

```bash
dotnet user-secrets set "Stripe:WebhookSigningSecret" "whsec_..." --project src/Meterly.Web
```

```bash
dotnet user-secrets set "Stripe:SecretKey" "sk_test_..." --project src/Meterly.Web
```

Restart both processes after setting the secret. `Meterly.Web` reports at startup whether the
webhook secret is configured; with none it answers **503** so Stripe keeps the event queued
rather than discarding it.

### 6.4 Fire synthetic events

```bash
stripe trigger customer.subscription.created
```

Useful for checking that the endpoint, signature and routing work. **It does not prove the
handlers**, because a triggered event is attached to a Stripe customer that no Meterly row
points at — which is exactly the `Skipped` case above, and it is the correct outcome. Expect:

| Command | Expected |
|---|---|
| `stripe trigger checkout.session.completed` | Stored, then **Skipped** — no matching attempt |
| `stripe trigger customer.subscription.created` | Stored, then **Skipped** — no matching customer |
| `stripe trigger customer.subscription.deleted` | Stored, then **Skipped** |

A `Skipped` row here is a **pass**: it proves the body verified, the row stored, the registry
routed, and the handler reached its decision. The only wrong answers are a 400 at the door or
a `Pending` row that never moves.

### 6.5 The real walkthrough

Synthetic events cannot prove the handlers. This can — do it through the UI:

1. Sign in, go to the pricing page, subscribe to **Pro monthly** with card `4242 4242 4242
   4242`, any future expiry, any CVC.
2. Expect, in the inbox: `checkout.session.completed` → **Processed**, and
   `customer.subscription.created` → **Processed**. In either order.
3. Check the database:

```sql
SELECT TOP 20 EventType, Status, AttemptCount, LastError, EventCreatedAt
FROM WebhookEvents ORDER BY ReceivedAt DESC;
```

```sql
SELECT s.StripeSubscriptionId, s.Status, s.TrialEndsAt, s.CurrentPeriodEnd,
       s.LastSyncedEventId, p.[Key], p.Interval
FROM Subscriptions s JOIN Plans p ON p.Id = s.PlanId;
```

4. The attempt should be `Completed`, the customer should have a `StripeCustomerId`, and the
   subscription should be `Trialing` with a `TrialEndsAt` 14 days out and a `CurrentPeriodEnd`
   that is **not null** — that last one is the check that `current_period_end` was read off the
   subscription *item* and not off the subscription object, where it no longer exists.

The rest of **done means** — trial converting, a payment failing and recovering, a mid-cycle
upgrade with proration, a credit pack, overage, cancellation — needs Stripe **test clocks** and
the `invoice.*` handlers. That is Phase 4.

---

## 7. When it does not work

| Symptom | Cause |
|---|---|
| **400**, "signature verification failed" | The secret does not match the sender. `stripe listen` prints its own, which is not a dashboard endpoint's |
| **400** after restarting `stripe listen` | New session, new secret. Re-set it |
| **400** on a payload that is obviously valid | Something parsed the body before verification. The HMAC covers the original bytes |
| **503** on every delivery | No webhook secret configured. Correct behaviour: Stripe keeps retrying |
| **405** | `GET` on the endpoint. It is POST-only |
| Everything returns **200**, nothing changes | Only `Meterly.Web` is running. Start `Meterly.Jobs` |
| Rows stuck at `Pending`, `AttemptCount` 0 | Same: nothing is draining the inbox |
| Rows stuck at `Processing` | A worker died mid-flight. The sweep returns them after 5 minutes |
| Every subscription dead-letters, "not in this deployment's plan configuration" | The price id is not in `Plans:Prices` — or is set for only one of the two processes |
| Subscription created, wrong quota | The plan did not change on upgrade. Billing is right and the product is wrong, which is why nothing in the billing code looks broken |
| Status applied, period is null | The subscription has no items, or the period was read off the subscription object |
| Events arrive out of order and the row flaps | The high-water mark is not being advanced in the same transaction as the snapshot |

---

## 8. The admin log

`/Admin/Webhooks` shows every delivery, its status, attempt count, last error and both
timestamps, filtered by status or event type, with a **Requeue** button on the rows that can
take one.

A dead-lettered row with no screen to show it on is the same as a lost event. Everything the
inbox does — keeping the raw payload, counting attempts, recording the last error, marking a
row terminal instead of discarding it — only pays off if somebody can see the result and act.

### Who can see it

Administrators are a list of email addresses in configuration (`Admin:Emails`), empty by
default, so a fresh clone has no admin and the page is unreachable. A matching address gets a
claim **at sign-in**, written by the server into the encrypted cookie; the page is guarded by
an authorization policy requiring that claim.

Why a configuration list rather than an `IsAdmin` column: a column needs a way to set it, and
that needs an answer to "who may grant admin" — a whole permissions model that teaches nothing
about Stripe. A list in configuration cannot be changed by anything the application itself
does, so no injection and no compromised account can add an admin. The cost, stated plainly:
changing it is a deployment, and a removed address keeps its claim until the cookie expires.

### Three properties worth knowing about

**The list does not render the payload.** Each payload is a verbatim Stripe event — customer
emails, amounts, provider ids, for every customer. The page model projects to a record that
has no payload field, so it is not in the query, not in memory and not reachable from the
view. A test asserts a seeded marker inside a payload never appears in the HTML.

**Requeue is a POST with an antiforgery token.** A GET that changes state is fired by mail
scanners, link previews and browser prefetchers, so hovering over a row would requeue it. The
token proves the request came from our own page — it is *not* an authorization check, and a
test confirms a signed-in non-admin holding a valid token is still refused.

**Requeue is status-guarded in the UPDATE itself**, not by loading the row and checking. Only
`DeadLettered` and `Skipped` qualify. `Processing` is excluded because a worker may hold the
claim right now, and setting it back to `Pending` would have the event applied twice
concurrently. Load-check-save leaves exactly the window the worker wins.

It also **does not reset the attempt count**, so a requeued row gets one further attempt and
dead-letters again immediately if the cause was not actually fixed — rather than spending two
more hours finding that out. And it **does not process the event**: it returns the row to the
queue, and the worker picks it up within five seconds. Running the handler inline in a web
request would undo the separation the whole design rests on.

---

## 9. Hardening left for later phases

Stated plainly, because an unfinished list reads as a finished one.

- **No `invoice.*` handlers yet** — payment success and failure, dunning, overage. Phase 4/5.
- **No detail view for a payload.** The log deliberately does not render it, so reading the
  raw event still needs a query. A detail page would need to be a separate, logged action
  rather than a column.
- **No alert when a dead-letter appears.** The log shows it; somebody has to look.
- **The 500-on-genuine-write-failure branch has no test** — it needs a database that accepts a
  connection and then refuses the write.
- **SQL Server concurrency is unproven.** The duplicate and claim tests run on SQLite, which
  has a different unique-violation error, no `rowversion`, and different locking. They prove
  the mechanism exists and is handled; they do not prove behaviour under real contention.
- **No alert on dead-letter depth.** The worker logs it; nothing pages anyone.
- **Admins are a configuration list**, so changing it is a deployment, and a removed address
  keeps its claim until the cookie expires. A real product wants roles from an IdP.

---

## See also

- [docs/checkout.md](checkout.md) — the write-ahead attempt row these handlers close out
- [docs/domain-model.md](domain-model.md) — `IExternallySynced` and the `Core` boundary
- [docs/playbook.md](playbook.md) — the consolidated rules and edge cases
