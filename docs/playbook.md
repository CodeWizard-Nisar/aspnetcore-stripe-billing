# Stripe integration playbook

Rules, trade-offs, edge cases and security practices, as applied in this repository.

Every rule below is either **implemented** (with the file that implements it) or **planned**
for a later phase. The distinction is kept deliberately visible: a playbook that reads as if
everything is done is worse than no playbook, because it stops you checking.

- Phase 1 — domain and data model, no Stripe. **Done.**
- Phase 2 — checkout. **Done.**
- Phases 3–6 — webhooks, failure paths, metered usage, tests and docs. **Not started.**

---

## Part 1 — What exists

### Phase 1: the domain and the schema

The organising idea is that **the local database is a replica of state Stripe owns.**
Subscriptions, invoices and payments live at Stripe; our rows are a cache of them, updated
by events that arrive duplicated, out of order, and sometimes not at all. Every structural
decision in Phase 1 follows from treating it as a replica rather than a source of truth.

| Piece | What it is |
|---|---|
| `Meterly.Core` | Domain entities. **Zero package references** — no Stripe, no EF Core, no ASP.NET |
| `Entity` | GUID v7 ids, `CreatedAt`/`UpdatedAt`, `rowversion` concurrency token |
| `Money` | `readonly record struct` of integer minor units + 3-letter currency |
| `BillingPeriod` | Half-open `[Start, End)` |
| `IExternallySynced` | Per-entity high-water mark for out-of-order events |
| `PlanCatalog` | The domain's price list — quotas, trials, overage in micros |
| `WebhookEvent` | The inbox table. Unique index on `StripeEventId` **is** the exactly-once mechanism |
| `ReconciliationIssue` | Recorded mismatches. Reconciliation never silently corrects |
| 10 tables | `InitialSchema` migration, all enums stored as text, no cascade deletes |

Architecture tests assert the `Core` boundary by inspecting the compiled assembly's
references, so the rule cannot rot into a convention.

### Phase 2: checkout

```
POST /billing/checkout  { "planKey": "pro-monthly" }
  → resolve key against server config        (400 / 503 on failure)
  → check Stripe is configured               (503 if not)
  → COMMIT CheckoutAttempt as Pending        ← before any network call
  → create Checkout Session                  (idempotency key from the row)
  → MarkSessionCreated, save, return redirectUrl
```

| Piece | What it is |
|---|---|
| `PlanCatalogue` | Key → price id, from `Plans:Prices` config, read once at startup |
| `CheckoutAttempt` | Intent log: customer, plan key, snapshotted price id, status, session id |
| `ICheckoutSessionGateway` | The seam. Real, unconfigured and fake implementations |
| `StripeFailureClassifier` | Transient vs permanent, testable without a network |
| `/billing/success`, `/billing/cancel` | Read state, render it, grant nothing |

**194 tests: 174 pass, 20 skipped on purpose** (the skipped ones are the specification for
five unimplemented learning exercises).

---

## Part 2 — Security rules

Ordered by how much damage getting them wrong does.

### S1. The client never names a price, an amount or a customer

**Implemented** — `CheckoutEndpoints.CheckoutRequest`.

The request body has exactly one field: an opaque plan key. No `priceId`, no `amount`, no
`currency`, no `customerId`, no `trialDays`.

Every field you add to a request body is a decision handed to the caller. A body that
cannot express "charge me $1 for Scale" does not need defending against that attack. This
is the difference between validating input and **not accepting it in the first place** —
the second needs no test to stay correct.

Posting a real Stripe price id returns 400. There is no code path that accepts one.

### S2. Identity comes from the signed cookie, never the request

**Implemented** — `CheckoutEndpoints.StartCheckoutAsync`.

The customer id is read from the authentication cookie. A `customerId` in the body is
ignored entirely — not rejected, ignored, because there is no property to bind it to.

Then: **the customer row is re-read from the database.** Signed does not mean *current*.
The cookie lasts seven days, and in that window an account can be deleted, merged, or
disabled for fraud while the cookie keeps asserting an identity the database no longer
agrees with. Taking payment details on behalf of a deleted customer is much easier to avoid
than to unwind.

### S3. Live keys cannot enter the repository or the process

**Implemented** — `StripeOptions.Validate()`, `scripts/check-no-live-keys.sh`, `.gitignore`.

Three independent layers, because one is a policy and three is a system:

1. `StripeOptions.Validate()` **throws at startup** on `sk_live_` or `rk_live_`, and
   requires `sk_test_`/`rk_test_`. Not configurable.
2. A pre-commit hook greps **staged content** (`git diff --cached`) for
   `(sk|rk)_live_[0-9A-Za-z]{8,}` and redacts matches in its own output.
3. `.gitignore` rules for `*sk_live*`, `*rk_live*`, `.env`, `*secrets.json`, `*.pfx`.

Keys live in user-secrets (`~/.microsoft/usersecrets/`) or the environment. `.env.example`
carries placeholders only.

> **Use restricted keys in production.** A checkout service needs
> `checkout_sessions:write`, `customers:write`, `prices:read` — not account-wide write.
> Stripe supports restricted keys (`rk_`); this project accepts them, and a real deployment
> should prefer them.

### S4. Never grant anything on a redirect

**Implemented** — `Pages/Billing/Success.cshtml.cs`.

The single most commonly got-wrong piece of a Stripe integration. Three independent
reasons, so fixing one does not help:

1. **The URL is attacker-controlled.** A GET with no secret in it; anyone can type
   `/billing/success?attempt=...`. Code that grants access there is an authorisation bypass.
2. **An honest redirect does not mean the money arrived.** It means Stripe accepted the
   payment *details*. Delayed-notification methods settle in days; a card can fail after
   the session completes.
3. **The customer may never arrive.** They can pay and close the tab, lose signal, or have
   the redirect eaten by a proxy. Fulfil-on-redirect never fulfils for those people — and
   they have been charged.

The webhook arrives regardless of what the browser does. One channel is best-effort and
attacker-controlled; the other is guaranteed and authenticated. Only the second may write.

### S5. Verify the webhook signature before parsing the body

**Implemented** — `StripeWebhookSignatureVerifier`, `WebhookEndpoints`. See
[webhooks.md](webhooks.md).

- `EventUtility.ValidateSignature` over the **raw request body bytes** and the signing
  secret. **Never** `JsonSerializer.Deserialize` first and verify after.
- The body is read as bytes and decoded with a **strict** UTF-8 decoder. The default decoder
  replaces invalid bytes with `U+FFFD`, silently altering the bytes the signature covered.
- Binding a `[FromBody]` parameter is the classic failure: the framework parses the stream
  first, and anything re-serialised has different key order or whitespace.
- A timestamp tolerance (300s) bounds the replay window. Widening it to fix a wrong clock
  widens the replay window by the same amount.
- An unverified payload is attacker-supplied JSON that names your customers and amounts. An
  endpoint that trusts it is a remote "make me a subscriber" API.
- The signing secret differs per endpoint and between test and live — and `stripe listen`
  prints its own, which is not a dashboard endpoint's.
- The envelope is parsed with `System.Text.Json`, not the SDK's typed model: coupling "is
  this authentic" to "does my SDK understand this payload" loses events at the door, with no
  row to look at.
- **Never 200 for a failure.** 503 when the secret is missing, 400 when the signature does
  not verify. A 200 turns a rotated secret into three days of silently discarded events.

### S6. Scope every lookup by owner

**Implemented** — both return pages filter on `CustomerId == customerId.Value`.

GUID v7 is timestamp-prefixed, so ids are *sequential-ish* and guessable in bulk. An
unscoped `FirstOrDefault(a => a.Id == id)` lets any account enumerate other people's
checkout history — which plans they shop for, when they failed to pay. The predicate costs
nothing; omitting it is the kind of bug found by someone else.

### S7. Do not store provider prose on customer-linked rows

**Implemented** — `StripeFailureClassifier`, `CheckoutAttempt.FailureReason`.

Stored: the HTTP status and Stripe's error **code** (`resource_missing`, `api_key_expired`)
— short, stable tokens that say what to fix.

Not stored: Stripe's **message**, which is prose for developers, unbounded in length, and
sometimes echoes request contents back. The full exception goes to the logs, where
retention and access rules differ from those on a customer record.

The reason is also truncated in the domain to fit its column. The save that records a
failure must not itself fail — losing the evidence at the moment it matters is the worst
possible time.

### S8. API callers get 401; browsers get a redirect — decided by `Accept`

**Implemented** — `AuthenticationSetup.WantsApiResponse`.

Cookie auth's default for an unauthenticated request is a 302 to the login page. For a
`fetch()` that means: follow the redirect, get 200 and a page of HTML, try to parse a login
form as JSON, and report a parse error far from the cause.

The rule keys off whether the caller accepts `text/html`, **not the path**. It used to be
"anything under `/billing`", which was correct until `/billing` had pages in it — then a
customer whose cookie expired while paying came back from Stripe to a bare 401.

### S9. `SameSite=Lax`, never `Strict`

**Implemented** — `AuthenticationSetup`.

`Strict` withholds the cookie on *any* cross-site request **including a top-level
navigation the user clicked towards** — exactly the 303 from `checkout.stripe.com` back to
the success page. With `Strict` the customer returns apparently signed out.

`Lax` makes one precise exception: cross-site top-level **GET** navigations carry the
cookie. Not POSTs, not iframes, not `fetch`. That keeps the CSRF protection that matters
and survives a payment return — which is why payment returns must be GETs.

Also set: `HttpOnly`, `SecurePolicy.Always`. A `Secure` cookie is never sent over `http`,
which is why a browser on `http://localhost:5080` appears permanently signed out.

### S10. Guard the return URL against open redirect

**Implemented** — `Pages/Account/SignIn.cshtml.cs` uses `Url.IsLocalUrl(returnUrl)`.

A `returnUrl` that is honoured without checking turns the login page into a phishing
redirector on your own domain.

### S11. Secure by default at the route group, not per endpoint

**Implemented** — `app.MapGroup("/billing").RequireAuthorization()`.

Per-endpoint attributes are opt-in, so the failure mode of forgetting one is a publicly
accessible billing endpoint — and nothing breaks, no test fails, it simply works for
everyone. On a group, the failure mode of adding an endpoint is that it is protected and
you must opt **out** deliberately. Secure-by-default beats secure-by-remembering.

### S12. Log ids, not identities

**Implemented** throughout `CheckoutEndpoints`.

Logged: customer id, attempt id, plan **key**, status codes, Stripe error codes.
Not logged: email, price ids, card details, anything from the cookie beyond the id, or
Stripe's raw error text.

Log levels carry meaning here:
- Unknown plan key → **Information**. Usually a stale bookmark; warning on every one trains
  people to ignore warnings. A *spike* is what matters, and a spike is visible at Information.
- Price not configured → **Error**. The deployment cannot take money; somebody should see
  it today.
- Could not record a failure → **Critical**. An attempt stuck at `Pending` is invisible to
  the sweep that looks for exactly that.

### S13. Test mode must be visible, not assumed

**Implemented** — undismissable banner in `_Layout.cshtml`, plus a startup log line.

`LogStripeConfiguration` writes "Stripe configured in TEST mode" in the first lines of the
log. `Validate()` is the safety net; this is the thing a human reads before they start
clicking buy buttons in an unfamiliar environment.

---

## Part 3 — Trade-offs

Each of these had a defensible alternative. What matters is that the cost was chosen, not
stumbled into.

| Decision | Chosen | Rejected | What it costs |
|---|---|---|---|
| Source of truth | Stripe; local DB is a replica | Local DB authoritative | Every write path needs ordering and idempotency defences |
| Stripe types in `Core` | Forbidden (opaque id *strings* allowed) | Convenience of SDK models | An adapter layer and mapping code |
| Money | Integer minor units; overage in micros | `decimal` | Formatting is a presentation concern; micros need a documented constant |
| Primary keys | Client-generated GUID v7 | Identity `int` | 16 bytes not 4 — bought because the id must exist **before** INSERT, for the idempotency key |
| Enums in SQL | Stored as text | `int` | A few bytes per row; buys readable rows during an incident |
| Checkout dedup | One idempotency key per attempt | Key per customer+plan | Two clicks make two sessions; one expires |
| Retries | `MaxNetworkRetries = 2` | 0, or 10 | A blip costs a sale (0) vs. a browser spinning for minutes (10) |
| Attempt navigation | No `customer.CheckoutAttempts` | Symmetry with other collections | Attempts are an append-only log; exposing it invites someone to enumerate ten thousand rows |
| Rejected plan keys | Write no row | Full audit of every click | Loses click-level analytics; prevents anyone with a session appending to a billing table in a loop |
| Empty plan catalogue | Warn and start; checkout 503s | Fail the startup probe | **Wrong for production** — a real product should fail its health check rather than take traffic it cannot sell to. Chosen so the repo can be cloned and run with no Stripe account |
| Success page | Renders state only | Retrieve session and fulfil | A customer sees "confirming" for a few seconds instead of instant confirmation |
| Return URLs | Built from the incoming request | Configured public base URL | **Wrong behind a load balancer** without forwarded headers; accepted as a local-dev shortcut, with the warning in the code |
| Reconciliation | Records issues, never self-heals | Auto-correct drift | Someone must read the issues; auto-correction hides the bug that caused the drift |

---

## Part 4 — Edge cases

The catalogue. Each one either bit us in this project or is a known trap guarded against.

### Configuration and startup

**The `:` separator silently eats your key.** `"pro:monthly"` in `appsettings.json` binds as
a nested *section*, so the dictionary entry never appears and the plan resolves as unknown
— with no error. Keys use a hyphen. The same applies to `__` in environment variables.
There is a test that *demonstrates* the failure, not just the fix.

**Numeric enum values.** `Enum.TryParse` happily accepts `"1-1"`. `Enum.IsDefined` plus a
leading-digit rejection closes it, so a caller cannot address plans by ordinal.

**Missing price vs. missing key.** 503 and 400 respectively. A 400 for a missing price
sends whoever is debugging into client code when the fault is a missing config line; a 500
suggests a crash and pages someone when the right answer is "an operator must finish
configuring this".

**A configured key that matches no plan** is logged at **Error**, louder than a missing
price: it means a price id exists pointing at something the domain does not sell, and left
alone it can take a real payment for a plan with no `Plan` row to attach a subscription to.

### The network call

**The lost response.** The request succeeds at Stripe, the response never arrives. Stripe
has a live session; without a pre-committed row we have no record we asked. This is the
entire reason the attempt row is written first.

**The idempotency key must predate the call.** Generated at call time, it is new on every
retry — so the retry creates the second session the key existed to prevent. Derived from a
committed row, it survives a crash, a restart and a redeploy.

**Reusing a key with different parameters is an error, not a replay.** Stripe rejects it.
This is why the key is per attempt: a customer switching Pro → Scale inside the 24-hour
window would otherwise get no session at all.

**Replaying a key returns the original response** for 24 hours. A key scoped to
customer+plan would hand an abandoned (possibly expired) session back to a customer
returning an hour later.

**429 and 409 are retryable 4xx.** Any rule built on the status code's first digit gets both
wrong. 409 specifically means "a request with this key is still in flight" — retrying is
correct and returns the original response once it settles.

**Two clicks make two sessions.** Accepted deliberately. Normally one is completed and the
other expires after 24 hours, emitting `checkout.session.expired`. Completing *both* from
two tabs would create two subscriptions — a **subscription-level** concern for Phase 3, not
something an idempotency key can solve.

**The orphaned session.** A transient failure marks the attempt `Failed`, but Stripe may
have created a session we never saw. Reusing it would need a lookup against the system that
just failed, on a path a human is waiting on — and the customer's intent may have changed.
Leave it: it expires, and reports back when it does. The general principle: **when recovery
requires a lookup against the system that just failed, start clean.**

**Recording a failure must not be cancellable.** If the customer's connection has gone, the
ambient `CancellationToken` is cancelled — passing it would abandon the write explaining
why. `CancellationToken.None`, deliberately.

**A cancelled request is not a payment failure.** `OperationCanceledException` filtered on
`cancellationToken.IsCancellationRequested` is rethrown, so a closed tab is not recorded as
Stripe refusing us — while a `TaskCanceledException` from an HTTP timeout still reaches the
classifier, where it is correctly transient.

### State transitions

**The same session id twice is a successful retry, not an error.** Throwing there fails the
retry path precisely when it worked. It is a no-op in every status, and it does **not** move
`SessionCreatedAt` — the first call is when the session came into existence.

**A different session id means the key failed.** Two live sessions exist, either can charge
a card, and overwriting discards the only handle on the first. Refused, with both ids in the
message — the exception exists to send someone to look at both.

**The slow 500.** Our call appeared to fail, we marked it `Failed`, Stripe had succeeded.
A session arriving for a terminal attempt is refused, keeping the conflict visible rather
than quietly reopening something a human acted on.

**Completed-then-Failed is a real sequence.** The webhook reporting completion can land
while our own call is still timing out. `Fail` does **not** demote a `Completed` attempt:
during a refund conversation the state you need is the one where money moved. The reason is
still recorded, so the row reads "this completed, and here is the error our call hit".

**The first failure reason wins.** A consequence overwriting its cause is how a root cause
gets lost.

**Abandonment cannot be a status.** Nothing tells us a customer closed the tab, so it is
derived from elapsed time — and from a *different* timestamp per status. `Pending` measures
from `CreatedAt` with a short window (an in-flight HTTP call); `SessionCreated` measures
from `SessionCreatedAt` with Stripe's 24-hour session lifetime. One window for both either
flags live customers as abandoned or lets lost calls sit unnoticed for a day.

### Stripe API specifics

**`Customer` and `CustomerEmail` are mutually exclusive.** Passing both is an API error.
With no Stripe customer yet, pass the email and let Stripe create one; the webhook links it
back.

**Session metadata does not propagate.** Metadata on the session stays on the session — not
on the subscription, invoices or charges, which are the objects whose webhooks you will
handle. Set it through `SubscriptionData.Metadata` to reach the subscription.

**`{CHECKOUT_SESSION_ID}` must not be URL-encoded.** Stripe substitutes the literal token;
`%7B` silently breaks it.

**Return URLs must be absolute.** And correct — see the load-balancer warning above.

### Schema

**SQL Server treats NULLs as equal for uniqueness.** A unique index on a nullable provider
id rejects the *second* NULL row. Every such index is filtered:
`WHERE [StripeCustomerId] IS NOT NULL`, `WHERE [StripeCheckoutSessionId] IS NOT NULL`,
`WHERE [StripeChargeId] IS NOT NULL`.

**Filtered indexes for hot queries.** `[Status] IN ('Pending','SessionCreated')` for the
attempt sweep, `[Status] IN ('Pending','Processing')` for the webhook inbox,
`[CallsRemaining] > 0` for credit packs, `[ReportedAt] IS NULL` for unreported usage. The
difference between a seek of the few open rows and a scan of every purchase ever made.

**No cascade deletes.** `DeleteBehavior.Restrict` everywhere. Billing rows are financial
records; a cascade is a silent way to destroy an audit trail.

**Optimistic concurrency is not optional.** Two webhook workers can load the same
subscription, both compute a new state, both save — and the second silently discards the
first. With a `rowversion` the second throws, the event returns to `Pending`, and the retry
re-reads. A lost update here is a subscription in the wrong state and a customer with the
wrong access.

**Out-of-order events need a high-water mark.** `IExternallySynced.ShouldApply` compares the
event's creation time with the last applied one. Events do not arrive in order.

### Testing

**A stub is a claim that the thing it replaces works.** The endpoint tests replaced cookie
authentication entirely, so the real cookie round-trip was never exercised — and that is
exactly the hole a run of 401s fell through. Something, somewhere, must test the real one.

**A `Secure` cookie needs an HTTPS base address in tests.** A `CookieContainer` honours the
attribute: over `http` it accepts the cookie and never sends it back, so every request looks
unauthenticated — the same reason a browser on `http://localhost:5080` appears signed out.

**`AddDbContext` registers options as *scoped*.** Generating an in-memory database name
inside the options lambda gives every *request* its own empty database. Sign-in wrote a
customer the next request could not see. One name per factory, fixed at construction.

**Swapping the EF provider needs more than `DbContextOptions<T>`.** Since EF Core 9,
`AddDbContext` also registers `IDbContextOptionsConfiguration<T>`, and *that* carries
`UseSqlServer`. Leave it behind and EF sees two providers and throws.

**Write-ahead ordering can only be tested from inside the call.** "The row exists
afterwards" cannot distinguish a row written before the call from one written after. The
fake gateway has an `OnCreate` hook that opens a fresh scope mid-call and reads committed
state — the one instant where the two designs differ.

**Template and parser cannot be checked by the compiler.** The plan key is assembled in
Razor and parsed in C# with no shared type. An opaque key is excellent for security
*because* the client cannot interpret it, which also means nothing tells the client when it
gets the format wrong. A test asserts every key the page renders resolves.

---

## Part 5 — Still ahead, and the questions already open

### Phase 3 — webhooks

**Largely implemented.** The endpoint, the inbox, the processor and the handlers for the
checkout and subscription lifecycle are in. Full treatment in
[webhooks.md](webhooks.md), including the local `stripe listen` recipe.

What was built, and the rule each piece encodes:

- Verify on raw bytes, then **store one row and return 200 fast**; process out of band.
  Slow processing inside the handler turns a dependency's bad day into a retry storm.
- The unique index on `StripeEventId` **is** the exactly-once mechanism. A duplicate insert
  violating it is the expected path, not an error — and it is detected by attempting the
  insert and then asking the database, never by matching a provider-specific error number.
- `AttemptCount` increments on *claim*, not on failure, so a worker that dies mid-process
  still consumes budget and a poison row eventually dead-letters.
- A stalled-row sweep returns rows abandoned by dead workers to `Pending`, **without**
  resetting the attempt count.
- Backoff is exponential with **equal jitter**. Handlers fail in groups; a pure exponential
  makes every one of them due at the same instant.
- The high-water mark refuses stale events and **accepts equal timestamps** — `created` is
  second-granularity, so rejecting equal would permanently drop one of the two events a trial
  conversion emits in the same second.
- The inbox turns at-least-once *delivery* into at-least-once *processing*, **not**
  exactly-once. Handler idempotency closes the remaining gap; nothing else will.

**The open question is now closed.** `checkout.session.expired` arriving for a completed
attempt is **skipped**, with the reason recorded, and the guard lives at the call site rather
than in `MarkExpired` — the entity already exposes `IsTerminal`, and a second definition of
one transition is how the two drift apart. Only the handler can produce the outcome worth
having: a row in the admin log saying an expiry arrived for an attempt that had already been
paid. Failed-then-Completed is handled the other way round and deliberately: Stripe's word
wins over our local guess, because a network error on the way back from a successful call
means the customer may well have paid.

**The admin log exists** at `/Admin/Webhooks`: every delivery with its status, attempt count
and last error, and a requeue button on `DeadLettered` and `Skipped` rows. Three rules it
encodes — the list never renders the payload, because one page showing every customer's
billing data is a different class of leak from one customer's own page; requeue is a POST with
an antiforgery token, because a GET that mutates is fired by prefetchers; and the requeue is
guarded inside the UPDATE rather than by an if, because `Processing` must be excluded and
load-check-save leaves the window a worker wins.

**Still open in Phase 3:** no `invoice.*` handlers, and SQL Server concurrency is unproven —
the duplicate and claim tests run on SQLite, which has a different unique-violation error, no
`rowversion` and different locking.

### Phases 4–6

- **4** — 3DS/SCA, dunning, Stripe **test clocks** (which is why `TimeProvider` is injected
  everywhere rather than reading `DateTimeOffset.UtcNow`), full and partial refunds.
- **5** — metered usage, quota and overage, nightly reconciliation that records issues.
- **6** — `webhooks.md`, `idempotency.md`, `testing.md`, `what-breaks-in-production.md`.

### Unimplemented by design

Five learning exercises, with skipped tests as their specification:
`Money.Add`/`Subtract`, `QuotaCalculator.Calculate`, `CreditPack.Consume`,
`CheckoutAttempt.IsAbandonedAt`.

---

## Part 6 — Checklist

Before a Stripe integration goes anywhere near real money:

- [ ] Request bodies cannot name a price, amount or customer
- [ ] Identity from a signed cookie or token, and the row re-read before charging
- [ ] Live keys refused at startup; secret scan on staged content; nothing in the repo
- [ ] Restricted (`rk_`) keys with the narrowest scope the service needs
- [ ] Webhook signature verified on **raw bytes**, with a timestamp tolerance
- [ ] Webhook handler stores and returns 200 fast; processing is out of band
- [ ] A unique constraint — not an `if` — enforces exactly-once
- [ ] Idempotency keys derived from state committed **before** the call
- [ ] Bounded, deliberate network retries
- [ ] Transient and permanent failures distinguished, and both recorded
- [ ] Nothing is granted on a redirect; the webhook is the only writer
- [ ] Every lookup scoped by owner
- [ ] Provider prose kept off customer-linked rows
- [ ] `SameSite=Lax`, `HttpOnly`, `Secure`; `Accept`-based 401-vs-redirect
- [ ] Optimistic concurrency on every externally-synced row
- [ ] Out-of-order defence (high-water mark) on every externally-synced row
- [ ] Reconciliation records issues rather than self-healing
- [ ] Time injected, not read from the ambient clock, so test clocks work
- [ ] Test mode visible in the UI **and** in the logs

---

## Reading

- [domain-model.md](domain-model.md) — the model, the `Core` boundary, the inbox, and why
  reconciliation never self-heals
- [checkout.md](checkout.md) — plan resolution, the attempt log, idempotency, the return pages
- [getting-started.md](getting-started.md) — running it locally, and diagnosing SQL Server
