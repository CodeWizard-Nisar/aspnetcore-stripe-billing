# Checkout

Phase 2. How a customer goes from clicking a button to having a Stripe Checkout Session,
and what the system knows at each point if something breaks on the way.

## The shape of the request

`POST /billing/checkout` takes one field:

```json
{ "planKey": "pro-monthly" }
```

No `customerId`, no `priceId`, no `amount`, no `currency`, no `trialDays`. Every field you
add to a request body is a decision handed to the caller, so the absent fields are the
design: the customer comes from the signed cookie, the price comes from server
configuration, and the trial length comes from the domain catalogue. A body that cannot
express "charge me $1 for Scale" does not need defending against that attack.

Posting a real Stripe price id gets a 400. The endpoint has no code path that accepts one.

## Resolving a plan key

`PlanCatalogue` maps a key to a price id, read once at startup from the `Plans:Prices`
section. Four outcomes, and the HTTP mapping is why there are four instead of a null:

| Outcome | Status | Meaning |
|---|---|---|
| `Ok` | — | resolved to a configured price |
| `UnknownPlanKey` | 400 | not a key we sell |
| `NotPurchasable` | 400 | real plan, but Free needs no subscription |
| `PriceNotConfigured` | 503 | we sell it; **this deployment** cannot |

The last one matters. A 400 there sends whoever is debugging into the client code looking
for a bad request when the fault is a missing line in configuration. A 500 would suggest a
crash and page somebody, when the correct response is "an operator needs to finish setting
this up".

### The configuration separator trap

Keys are `pro-monthly`, not `pro:monthly`, because `:` is ASP.NET Core's configuration
hierarchy separator — `"pro:monthly"` silently binds as a nested section and the dictionary
entry never appears. The same applies to `__` in environment variables. There is a test
that demonstrates the failure rather than just asserting the fix.

## The attempt row, written first

Between "we decided to call Stripe" and "we received Stripe's answer" is the only window in
this system where state can exist at Stripe and nowhere else. If the process dies, or the
response is lost in transit, Stripe has a live Checkout Session and we have no record that
we asked for one. The customer can complete a purchase we cannot explain, and the first
sign of it is a webhook citing an unknown session id.

So `CheckoutAttempt` is committed **before** the call:

```
record intent  →  perform action  →  record outcome
```

A `Pending` attempt with no session id is then not a mystery — it is evidence that
something was lost mid-call, and Phase 5's reconciliation can ask Stripe what happened.
This is a write-ahead log applied to a network call.

Two details follow from it:

- **The price id is snapshotted onto the row**, not re-derived later. Configuration
  changes; a webhook arriving in three days must be matched against what we actually sent.
  A snapshot is evidence, a re-derivation is a guess.
- **Rejected plan keys write nothing.** They never reach Stripe, so there is no
  lost-response window to guard — and storing them would let anyone with a session append
  to a billing table in a loop.

## Idempotency

The key is `checkout:{attempt.Id}`, derived from the row rather than generated at call
time. That is the whole trick: an idempotency key is only worth anything if a **retry
presents the same key**. A key minted just before the HTTP call is new on every attempt, so
the retry after a timeout creates the second session the key existed to prevent. Deriving
it from committed state means it survives a crash, a restart and a redeploy.

`MaxNetworkRetries = 2` on the Stripe client. Zero is wrong because a dropped connection is
usually transient and failing a purchase on the first blip loses a sale. Ten is wrong
because the retries happen inside a request a human is waiting on. The retries are safe
**only** because the SDK resends the key with them; without it they are a way to charge
someone twice.

### Why the key is per attempt, not per customer and plan

A key scoped to "this customer buying this plan" would stop duplicate sessions, and break
worse things:

- Start checkout, abandon, come back an hour later: same key, within Stripe's 24-hour
  window, so the **original response is replayed** — handing back a session they already
  abandoned, possibly already expired.
- Switch from Pro to Scale inside that window: the key is reused with different parameters,
  which Stripe rejects outright. No session at all.

The key answers *"did this exact request already happen?"*, not *"has this customer already
bought?"*. Those are different questions at different layers. Two clicks produce two
attempts, two keys and two sessions; only one is ever completed and the other expires,
which is what `CheckoutAttemptStatus.Expired` records.

## When Stripe fails

Classified behind the gateway, so no Stripe type reaches the web layer:

| Failure | Kind | Response |
|---|---|---|
| Connection error, no response | Transient | 503 + `Retry-After` |
| 5xx | Transient | 503 + `Retry-After` |
| 429 rate limited | Transient | 503 + `Retry-After` |
| 409 key still in flight | Transient | 503 + `Retry-After` |
| Other 4xx (rejected) | Permanent | 500, no retry |
| Unexpected exception | Permanent | 500, no retry |

**429 is a retryable 4xx**, which is precisely why this is a classifier and not a
`status >= 500` check at the call site. 409 likewise.

Neither case returns a 4xx to the customer. Their plan key was validated against the
catalogue long before this point, so by definition they did nothing wrong; blaming them
sends whoever debugs it to the browser instead of the logs.

The stored reason carries the status and Stripe's error code — short, stable tokens that
say what to fix — but **not** Stripe's prose message, which can be long and sometimes
echoes request contents back onto a row linked to a customer. The full exception goes to
the logs, where retention rules differ.

A transient failure still marks the attempt `Failed`, even though we cannot know whether a
session was created. The row does not claim no session exists; it claims **we never saw
one**. `Failed` + null session id + stored idempotency key is exactly the input
reconciliation needs. The orphaned session, if there is one, goes unused and Stripe expires
it after 24 hours — emitting `checkout.session.expired`, so even the orphan reports back.

The save that records a failure uses `CancellationToken.None`. If the customer's connection
has already gone, the ambient token is cancelled, and passing it would abandon the write
that records why. The one save that must not be cancellable is the one explaining a
failure.

## Returning from Stripe

**The success page grants nothing.** This is the most commonly got-wrong piece of a Stripe
integration, and there are three independent reasons:

1. **The URL is under the customer's control.** It is a GET with no secret in it; anyone
   can type one. Code that grants access there is an authorisation bypass.
2. **An honest redirect does not mean the money arrived.** Reaching the page means Stripe
   accepted the payment *details*. Delayed-notification methods settle in days, and a card
   can still fail after the session completes.
3. **The customer may never arrive.** They can pay and close the tab, lose signal, or have
   the redirect eaten by a proxy. An integration that fulfils on redirect never fulfils for
   those people — and they have been charged.

The webhook arrives regardless of what the browser does. That is why it, and not the page,
is the authority. The cancel page is the mirror image: coming back only means the browser
returned, so the attempt is **not** marked failed — the session may still be open in
another tab.

Both pages scope their lookup to the signed-in customer. GUID v7 is timestamp-prefixed and
so guessable enough that an unscoped lookup would let any account walk other people's
checkout history.

### SameSite=Lax, not Strict

The auth cookie is `SameSite=Lax` deliberately. `Strict` withholds the cookie on any
cross-site request *including a top-level navigation the user clicked towards* — which is
exactly the 303 from `checkout.stripe.com` back to our success page. With `Strict` the
customer returns apparently signed out. `Lax` makes one exception, for cross-site top-level
GET navigations, which keeps the CSRF protection that matters and survives a payment
return.

Relatedly: the rule deciding 401-vs-redirect keys off the `Accept` header, not the path. It
used to be "anything under `/billing`", which was fine until `/billing` had pages in it — a
customer whose cookie expired while paying would come back to a bare 401 at the worst
possible moment.

## What is deliberately not here

- No subscription is created or activated. That is Phase 3's webhook handler.
- The success page does not retrieve the session from Stripe. It would be authentic but
  adds a provider round-trip to the path the customer is watching, still cannot prove the
  payment cleared, and creates a second source of truth.
- Return URLs are built from the incoming request, which is **wrong behind a load balancer**
  without forwarded-headers middleware. A real deployment configures a public base URL.
