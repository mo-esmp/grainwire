using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.TestingHost;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// What stops a silo with rules rooms from starting: a rules room with no rules service, and options that are not
/// valid.
/// </summary>
public sealed class RulesStartupTests
{
    private static (RulesValidator Validator, LogCapture Log, ServiceProvider Services) Validator(
        Action<GrainWireSiloBuilder> configure, params Type[] rooms)
    {
        ServiceCollection services = new();
        LogCapture log = new("GrainWire.Rules");
        services.AddLogging();
        log.AddTo(services);
        services.Configure<GrainTypeOptions>(o =>
        {
            foreach (Type room in rooms)
            {
                o.Classes.Add(room);
            }
        });
        configure(new GrainWireSiloBuilder(services));
        ServiceProvider provider = services.BuildServiceProvider();
        RulesValidator validator = provider.GetServices<ILifecycleParticipant<ISiloLifecycle>>().OfType<RulesValidator>().Single();
        return (validator, log, provider);
    }

    private static string Refusal(Action<RulesOptions> configure)
    {
        (RulesValidator validator, _, ServiceProvider services) = Validator(gw => gw.AddRules("rules", configure), typeof(RulesTestRoom));
        using (services)
        {
            return Assert.Throws<InvalidOperationException>(validator.Check).Message;
        }
    }

    [Fact]
    public void A_valid_rules_service_starts_and_one_called_unsigned_over_the_network_is_warned_about()
    {
        (RulesValidator validator, LogCapture log, ServiceProvider services) = Validator(gw => gw
            .AddRules("rules", o => o.Url = new Uri("https://rules.internal/chess/decide"))
            .AddRules("rules-signed", o =>
            {
                o.Url = new Uri("https://rules.internal/chess/decide");
                o.SigningSecret = RulesRooms.Secret;
            })
            .AddRules("rules-none", o => o.Url = new Uri("http://127.0.0.1:5310/decide"))
            .AddRules("rules-presence", o => o.Url = new Uri("http://localhost:5310/decide")),
            typeof(RulesTestRoom), typeof(SignedRulesRoom), typeof(TrustingRulesRoom), typeof(PresenceRulesTestRoom), typeof(CounterRoom));
        using (services)
        {
            validator.Check();
            LogEntry warning = Assert.Single(log.Entries());
            Assert.Equal(LogLevel.Warning, warning.Level);
            Assert.Contains("room type rules at https://rules.internal/chess/decide is called without a signature", warning.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_rules_room_whose_room_type_has_no_rules_service_stops_the_silo()
    {
        (RulesValidator validator, _, ServiceProvider services) = Validator(
            gw => gw.AddRules("rules", o => o.Url = new Uri("http://127.0.0.1/decide")),
            typeof(RulesTestRoom), typeof(SignedRulesRoom));
        using (services)
        {
            Assert.Equal(
                "SignedRulesRoom is a rules room of the room type 'rules-signed', which has no rules service: add one with AddRules(\"rules-signed\", ...) in AddGrainWire.",
                Assert.Throws<InvalidOperationException>(validator.Check).Message);
        }
    }

    [Fact]
    public void A_missing_or_wrong_url_a_short_secret_a_limit_below_one_and_a_timeout_that_is_not_positive_each_stop_the_silo()
    {
        Assert.Equal("The rules service of room type 'rules' has no Url: set RulesOptions.Url in AddRules.", Refusal(_ => { }));
        Assert.Contains("which is not an absolute http or https address", Refusal(o => o.Url = new Uri("ftp://rules/decide")), StringComparison.Ordinal);
        Assert.Contains("which is not an absolute http or https address", Refusal(o => o.Url = new Uri("/decide", UriKind.Relative)), StringComparison.Ordinal);

        static void Valid(RulesOptions o) => o.Url = new Uri("http://127.0.0.1/decide");
        Assert.Equal("The rules service of room type 'rules' has a SigningSecret of 31 characters; it needs at least 32.",
            Refusal(o =>
            {
                Valid(o);
                o.SigningSecret = new string('s', 31);
            }));
        Assert.Contains("has a Timeout of 00:00:00; it must be positive and finite.", Refusal(o =>
        {
            Valid(o);
            o.Timeout = TimeSpan.Zero;
        }), StringComparison.Ordinal);
        Assert.Equal("The rules service of room type 'rules' has MaxConcurrentCalls = 0; it must be at least 1.", Refusal(o =>
        {
            Valid(o);
            o.MaxConcurrentCalls = 0;
        }));
        Assert.Contains("MaxWaitingCalls = 0", Refusal(o =>
        {
            Valid(o);
            o.MaxWaitingCalls = 0;
        }), StringComparison.Ordinal);
        Assert.Contains("MaxStateBytes = -1", Refusal(o =>
        {
            Valid(o);
            o.MaxStateBytes = -1;
        }), StringComparison.Ordinal);
        Assert.Contains("MaxDecisionBytes = 0", Refusal(o =>
        {
            Valid(o);
            o.MaxDecisionBytes = 0;
        }), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_silo_with_a_rules_room_that_has_no_rules_service_does_not_start()
    {
        TestClusterBuilder builder = new(1);
        builder.AddSiloBuilderConfigurator<OneRulesServiceOnly>();
        TestCluster cluster = builder.Build();
        try
        {
            Exception failure = await Assert.ThrowsAnyAsync<Exception>(() => cluster.DeployAsync()).WaitAsync(TimeSpan.FromSeconds(60));
            List<string> messages = [];
            for (Exception? e = failure; e is not null; e = e.InnerException)
            {
                messages.Add(e.Message);
                if (e is AggregateException aggregate)
                {
                    messages.AddRange(aggregate.InnerExceptions.Select(i => i.ToString()));
                }
            }

            Assert.Contains(messages, m => m.Contains("which has no rules service", StringComparison.Ordinal));
        }
        finally
        {
            await cluster.DisposeAsync();
        }
    }

    private sealed class OneRulesServiceOnly : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder) =>
            TestSilo.Configure(siloBuilder, gw => gw.AddRules("rules", o => o.Url = new Uri("http://127.0.0.1/decide")));
    }
}
