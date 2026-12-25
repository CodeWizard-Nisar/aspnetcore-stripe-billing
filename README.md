# aspnetcore-stripe-billing

Production-grade Stripe billing in ASP.NET Core 10, built as a public reference project.
Subscriptions, trials, metered overage and one-off purchases — with the parts that
actually break in production: duplicate and out-of-order webhooks, idempotency keys, 3-D
Secure, dunning and reconciliation.

**Stripe test mode throughout.** The application refuses to start with a live key.

---

## The product: "Meterly"

A fictional developer API, deliberately tiny so that the billing logic is the subject.

| Plan | Price | Included calls | Trial |
|---|---|---|---|
| Free | $0 | 1,000/month | — (no card) |
| Pro | $29/mo or $290/yr | 50,000/month | 14 days |
| Scale | $99/mo or $990/yr | 500,000/month | — |

- **Credit packs** — $49 for 100,000 extra calls, one off. Credits do not reset with the
  billing period.
- **Overage** — $0.001 per call above the allowance, billed at period end.

## Why this repository exists

Most Stripe tutorials stop at "create a Checkout Session and redirect". That is the easy
20%. This one is about the other 80%:

- A webhook is delivered **twice**. Does the customer get two credit packs?
- A webhook is delivered **out of order**. Does a converted trial revert to trialing?
- Your handler **crashes**. Is the event gone, or can you replay it?
- A card needs **3-D Secure** and the customer closes the tab. What state are you in?
- Your database says `active` and Stripe says `canceled`. **Which one is wrong?**
- An outbound call **times out**. Did it succeed? Is retrying safe?

## Status

Built in six phases, each one explained before it is written. **Push after every phase**,
finished or not — a public repository that is visibly growing is part of the point.

| Phase | | |
|---|---|---|
| 1 | **Domain and data model** | ✅ done |
| 2 | **Checkout:** plan resolution, attempt log, idempotency, failure paths | ✅ done |
| 3 | Webhooks: signatures, inbox, exactly-once, ordering, dead-lettering | — |
| 4 | Failure paths: 3DS, dunning, test clocks, refunds | — |
| 5 | Metered usage and nightly reconciliation | — |
| 6 | Tests and docs | — |

**Done means:** subscribe to Pro with a trial → trial converts → a payment fails and
recovers → upgrade to Scale mid-cycle with proration → buy a credit pack → exceed quota and
get billed overage → cancel. Every step visible in the admin timeline.

## Repository layout

```
src/
  Meterly.Core             domain model and rules — ZERO package references, no Stripe types
  Meterly.Billing          Stripe integration and webhook processing (Stripe.net lives here)
  Meterly.Infrastructure   EF Core 10, SQL Server, migrations
  Meterly.Web              Razor Pages + API
  Meterly.Jobs             Worker: reconciliation, dunning, inbox draining
tests/
  Meterly.Tests            unit, architecture and (Phase 6) integration tests
docs/
  domain-model.md          Phase 1 — the model, and why it is shaped this way
  checkout.md              Phase 2 — plan resolution, the attempt log, idempotency
  playbook.md              rules, trade-offs, edge cases and security practices
```

The boundary between `Core` and `Billing` is enforced by a test, not a convention:
[`CoreBoundaryTests`](tests/Meterly.Tests/Architecture/CoreBoundaryTests.cs) fails the
build if `Meterly.Core` ever acquires a reference to Stripe.net, EF Core or ASP.NET Core.

## Requirements

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) — the current LTS,
  supported to November 2028. **Do not target .NET 8 or 9**; both left support on
  10 November 2026.
- A SQL Server to talk to. Either **Docker** (`docker compose up -d sqlserver`, below), or
  on Windows **SQL Server LocalDB**, which ships with Visual Studio and needs no Docker and
  no administrator rights — see
  [docs/getting-started.md](docs/getting-started.md#no-docker-alternative-sql-server-localdb).
- [Stripe CLI](https://stripe.com/docs/stripe-cli), from Phase 2

## Getting started

```bash
git clone https://github.com/CodeWizard-Nisar/aspnetcore-stripe-billing.git
cd aspnetcore-stripe-billing
```

```bash
git checkout develop
```

> Development happens on `develop`. A clone lands on `main`, so check out `develop` first or
> you will be looking at an empty repository and wondering where the project went.

```bash
docker compose up -d sqlserver
```

```bash
dotnet run --project src/Meterly.Web
```

The app applies migrations and seeds the plan catalogue on first run in Development, then
serves the pricing page on **https://localhost:7021** (or http://localhost:5080).

First time only, so the browser trusts the development certificate:

```bash
dotnet dev-certs https --trust
```

> SQL Server accepts TCP connections several seconds before it accepts a **login**, so
> starting the app immediately after the container can still fail. Wait for
> `docker compose ps` to show `Up (healthy)`. If you cannot connect at all, work through
> [docs/getting-started.md](docs/getting-started.md) — it covers the port-1433 clash with
> an existing SQL Server install, which is the usual cause on a work machine.

```bash
dotnet test
```

> 341 tests pass. 16 are **skipped on purpose** — they are the specification for the
> `// TODO(nisar)` exercises described below.

### The admin webhook log (from Phase 3)

`/Admin/Webhooks` shows every Stripe delivery, its status, attempt count and last error, and
lets a human requeue a dead-lettered row. **It has no admin by default** — the most sensitive
page in the application, since every row is another customer's billing activity, is
unreachable until you name yourself:

```bash
dotnet user-secrets set "Admin:Emails:0" "you@example.com" --project src/Meterly.Web
```

Sign in again afterwards: the claim is written into the cookie at sign-in, so the change does
not reach an existing session. See [docs/webhooks.md](docs/webhooks.md) for what the page
deliberately does not show, and why requeue is guarded the way it is.

### Stripe keys (from Phase 2)

Keys never go in a file inside the repository. Use user-secrets, which stores them under
`~/.microsoft/usersecrets/`:

```bash
dotnet user-secrets set "Stripe:SecretKey" "sk_test_..." --project src/Meterly.Web
```

See [`.env.example`](.env.example) for the full list. Get test keys from
[dashboard.stripe.com/test/apikeys](https://dashboard.stripe.com/test/apikeys) — note
`/test/` in the URL.

**Meterly refuses to start with a key beginning `sk_live_`.** That check is in
[`StripeOptions.Validate()`](src/Meterly.Billing/Configuration/StripeOptions.cs) and is not
configurable. There is also a pre-commit hook that greps staged content for live keys,
because `.gitignore` matches filenames and the way a key actually reaches a repository is
pasted into a file that is already tracked:

```bash
ln -s ../../scripts/check-no-live-keys.sh .git/hooks/pre-commit
```

## Learning exercises

This project is built to be learned from, so several pieces are deliberately left
unimplemented, marked `// TODO(nisar)` with a hint. Each is a place where two answers
compile and only one is right. The skipped tests are the specification.

| Where | The decision it forces |
|---|---|
| `Money.Add` / `Subtract` | What happens when currencies differ — and what zero means |
| `QuotaCalculator.Calculate` | Plan allowance or credits first? And where does overage round? |
| `CreditPack.Consume` | Why is time a parameter? What does an expired pack do? |
| `CheckoutAttempt.IsAbandonedAt` | Which timestamp the clock runs from, and why it differs per status |

## Reading

- [docs/getting-started.md](docs/getting-started.md) — running it locally, and a
  step-by-step guide to diagnosing a SQL Server connection failure
- [docs/domain-model.md](docs/domain-model.md) — the model, the `Core` boundary, why the
  webhook table is an inbox, and why reconciliation never self-heals
- [docs/checkout.md](docs/checkout.md) — why the attempt row is written before Stripe is
  called, why the idempotency key is per attempt, and why the success page grants nothing
- [docs/webhooks.md](docs/webhooks.md) — the inbox pattern end to end, the four defences a
  delivery meets, and **the recipe for running it against real test-mode events** with
  `stripe listen`, including what to expect and what breaks
- [docs/playbook.md](docs/playbook.md) — **the consolidated reference**: every security
  rule, trade-off and edge case, marked implemented or planned

Coming in later phases: `docs/idempotency.md`, `docs/testing.md`,
`docs/what-breaks-in-production.md`.

## Licence

MIT.
