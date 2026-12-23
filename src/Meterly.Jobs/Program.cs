using Meterly.Billing;
using Meterly.Billing.Catalog;
using Meterly.Billing.Configuration;
using Meterly.Infrastructure;
using Meterly.Jobs.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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

// The same startup report the web app prints, and for a sharper reason here.
//
// A misconfigured price mapping in the web app shows up immediately, as a 503 at checkout.
// In THIS process it shows up as nothing at all: events arrive, get stored, and quietly
// dead-letter in a log nobody is tailing. Naming the missing plans at startup turns a
// silent two-hour failure into one line printed before the first event is drained.
var startupLogger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Meterly.Jobs");

BillingServiceCollectionExtensions.LogCatalogueConfiguration(
    host.Services.GetRequiredService<PlanCatalogue>(),
    startupLogger);

BillingServiceCollectionExtensions.LogStripeConfiguration(
    host.Services.GetRequiredService<StripeOptions>(),
    startupLogger);

await host.RunAsync();
