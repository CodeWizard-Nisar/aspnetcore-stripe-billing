using Meterly.Billing;
using Meterly.Billing.Configuration;
using Meterly.Billing.Webhooks;
using Meterly.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Meterly.Tests.Billing;

/// <summary>
/// Tests the guard that keeps this project in test mode, and the wiring that decides which
/// Stripe implementations a process gets.
/// </summary>
/// <remarks>
/// These exist because step 1 MOVED the live-key guard. It used to run while services were
/// being registered; it now runs when StripeOptions is first resolved. That is a better place
/// — see the comment in AddMeterlyBilling — but a safety net nobody tests is a safety net
/// nobody notices the loss of, and this one is the difference between a reference project and
/// a process taking real money.
/// </remarks>
public sealed class StripeOptionsTests
{
    private static StripeOptions Options(
        string secretKey = "sk_test_meterly_tests_only",
        string webhookSecret = "whsec_meterly_tests_only") =>
        new()
        {
            SecretKey = secretKey,
            PublishableKey = "pk_test_meterly_tests_only",
            WebhookSigningSecret = webhookSecret,
        };

    [Theory]
    [InlineData("sk_live_abc123")]
    [InlineData("rk_live_abc123")]
    public void A_live_key_is_refused(string liveKey)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Options(liveKey).Validate());

        Assert.Contains("TEST MODE", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not_a_key")]
    [InlineData("pk_test_wrong_kind_of_key")]
    public void A_key_that_is_neither_test_nor_live_is_refused(string key) =>
        Assert.Throws<InvalidOperationException>(() => Options(key).Validate());

    [Fact]
    public void A_secret_key_with_no_signing_secret_is_refused() =>
        // The deliberate asymmetry: NO keys at all is a fresh clone and is allowed to run,
        // but a secret key with no webhook secret is a half-configured billing integration
        // and must not start. Half-configured is the dangerous state — checkout works, money
        // moves, and nothing ever comes back to record what happened.
        Assert.Throws<InvalidOperationException>(() => Options(webhookSecret: string.Empty).Validate());

    [Fact]
    public void A_complete_test_configuration_passes()
    {
        Options().Validate();

        Assert.True(Options().IsTestMode);
        Assert.True(Options().IsConfigured);
        Assert.True(Options().IsWebhookConfigured);
    }

    [Fact]
    public void The_two_configured_flags_are_independent()
    {
        // Presence only, never validity — the two questions have different answers and
        // different remedies. See the remarks on StripeOptions.IsConfigured.
        Assert.False(Options(secretKey: string.Empty).IsConfigured);
        Assert.True(Options(secretKey: string.Empty).IsWebhookConfigured);
        Assert.False(Options(webhookSecret: string.Empty).IsWebhookConfigured);
        Assert.True(Options(webhookSecret: string.Empty).IsConfigured);
    }

    [Fact]
    public void Resolving_the_options_from_the_container_refuses_a_live_key()
    {
        var services = BuildServices(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "sk_live_should_never_run",
            ["Stripe:WebhookSigningSecret"] = "whsec_meterly_tests_only",
        });

        using var provider = services.BuildServiceProvider();

        // The guard still fires, just later. Program.cs resolves StripeOptions immediately
        // after Build(), so in the real application this is still a failure to boot rather
        // than a failure at the first customer's checkout.
        var exception = Assert.Throws<InvalidOperationException>(
            provider.GetRequiredService<StripeOptions>);

        Assert.Contains("TEST MODE", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Configuration_added_after_registration_is_still_honoured()
    {
        // THE REGRESSION TEST FOR THE DEFECT STEP 1 FOUND.
        //
        // AddMeterlyBilling used to read the Stripe section while it was registering services
        // and pick its implementations from that snapshot. A host is free to add configuration
        // sources afterwards — WebApplicationFactory does, and so does any remote
        // configuration provider — and those sources were invisible to that snapshot. Because
        // the committed appsettings.json ships empty Stripe values, the result under the test
        // host was a process that had a perfectly good signing secret and had still wired up
        // the "not configured" verifier, answering every webhook with a 503.
        //
        // The symptom to remember is that nothing looked broken: the app started, the startup
        // log said "configured in TEST mode" (because THAT line reads the options through DI),
        // and only the behaviour disagreed.
        var configuration = new ConfigurationManager();

        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:WebhookSigningSecret"] = string.Empty,
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddMeterlyBilling(configuration);

        // Layered AFTER the registrations, which is the whole point.
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:WebhookSigningSecret"] = "whsec_added_after_registration",
        });

        using var provider = services.BuildServiceProvider();

        Assert.IsType<StripeWebhookSignatureVerifier>(
            provider.GetRequiredService<IWebhookSignatureVerifier>());
    }

    [Fact]
    public void A_process_with_no_signing_secret_gets_the_refusing_verifier()
    {
        var services = BuildServices(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = string.Empty,
            ["Stripe:WebhookSigningSecret"] = string.Empty,
        });

        using var provider = services.BuildServiceProvider();

        Assert.IsType<UnconfiguredWebhookSignatureVerifier>(
            provider.GetRequiredService<IWebhookSignatureVerifier>());
    }

    [Fact]
    public void The_webhook_processor_resolves_with_scope_validation_on()
    {
        var services = BuildServices(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "sk_test_meterly_tests_only",
            ["Stripe:WebhookSigningSecret"] = "whsec_meterly_tests_only",
        });

        // The worker's shape: a scoped DbContext under a singleton processor.
        services.AddDbContext<MeterlyDbContext>(options => options.UseInMemoryDatabase("di-validation"));

        // validateScopes: true is what makes this test worth writing. WebhookProcessor is a
        // SINGLETON whose collaborators — the handler registry, and through it every handler,
        // and through those a DbContext — are SCOPED. Inject any of them through the
        // constructor and the container captures a scoped service in a singleton: the whole
        // process then shares one DbContext for its entire lifetime, accumulating tracked
        // entities until it dies. That is why the processor takes IServiceScopeFactory and
        // opens a scope per event, and this asserts the container agrees.
        using var provider = services.BuildServiceProvider(validateScopes: true);

        var processor = provider.GetRequiredService<WebhookProcessor>();

        Assert.NotNull(processor);

        // And the registry really is reachable from a scope, which is where the processor asks
        // for it — with the handlers AddMeterlyBilling registered actually in it. Asserting the
        // event types rather than just a non-null registry is what catches the registration
        // mistake that matters: registering a handler as its concrete type resolves to an
        // empty registry, and the symptom of that is not a startup failure but every event
        // being quietly marked Skipped.
        using var scope = provider.CreateScope();

        var registry = scope.ServiceProvider.GetRequiredService<WebhookEventHandlerRegistry>();

        Assert.Contains("checkout.session.completed", registry.HandledEventTypes);
        Assert.Contains("checkout.session.expired", registry.HandledEventTypes);
        Assert.Contains("customer.subscription.created", registry.HandledEventTypes);
        Assert.Contains("customer.subscription.updated", registry.HandledEventTypes);
        Assert.Contains("customer.subscription.deleted", registry.HandledEventTypes);
    }

    private static ServiceCollection BuildServices(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        var services = new ServiceCollection();

        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddMeterlyBilling(configuration);

        return services;
    }
}
