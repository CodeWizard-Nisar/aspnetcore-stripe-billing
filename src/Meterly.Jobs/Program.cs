using Meterly.Billing;
using Meterly.Infrastructure;
using Meterly.Jobs.Workers;

// The Worker host. Deliberately a SEPARATE PROCESS from Meterly.Web, not a hosted
// service inside it.
//
// WHY that separation is worth a whole project: the work here is long-running and bursty
// — draining the webhook inbox, walking the dunning ladder, reconciling every
// subscription against Stripe nightly. Run inside the web app, that work competes with
// request threads for the thread pool, scales with your web tier (so three web instances
// means three copies of the nightly job racing each other), and dies whenever you deploy
// mid-sweep. Separating them means the webhook endpoint stays fast under load no matter
// what the reconciliation job is doing — which is exactly the property Phase 3 depends on.

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddMeterlyInfrastructure(builder.Configuration);

// Added in phase 3: the worker needs the inbox processor and the handler registry. It also
// picks up StripeOptions, which means this process refuses to start on a live key too — the
// guard belongs to every process that touches billing, not only the web app.
builder.Services.AddMeterlyBilling(builder.Configuration);

builder.Services.AddHostedService<WebhookInboxWorker>();

var host = builder.Build();
await host.RunAsync();
