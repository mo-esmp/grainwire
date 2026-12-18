using System.Diagnostics.Metrics;
using System.Reflection;
using System.Runtime.Loader;
using GrainWire.Client;
using GrainWire.Internal;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using static GrainWire.Tests.Support.Polling;

namespace GrainWire.Tests;

/// <summary>
/// .NET calls a listener inside the call that creates an instrument. A listener here throws then, for every host that
/// starts meanwhile, so this is a collection of its own that never runs beside another.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MetricsRegistrationCollection
{
    public const string Name = "metrics-registration";
}

[Collection(MetricsRegistrationCollection.Name)]
public sealed class MetricsRegistrationTests
{
    /// <summary>A listener that throws when it is told of an instrument of GrainWire's: of the one named, or of every one.</summary>
    private sealed class Refusing : IDisposable
    {
        private readonly MeterListener _listener = new();
        private int _thrown;

        public Refusing(string? instrumentName = null)
        {
            _listener.InstrumentPublished = (instrument, _) =>
            {
                if (instrument.Meter.Name.StartsWith("GrainWire", StringComparison.Ordinal)
                    && (instrumentName is null || instrument.Name == instrumentName))
                {
                    Interlocked.Increment(ref _thrown);
                    throw new InvalidOperationException("listener");
                }
            };
        }

        public int Thrown => Volatile.Read(ref _thrown);

        /// <summary>Starts to listen. It throws for an instrument that exists already, as the listener's own call.</summary>
        public Refusing Start()
        {
            try
            {
                _listener.Start();
            }
            catch (InvalidOperationException)
            {
                // An instrument of an earlier test's host. What matters is what is created from here on.
            }

            Interlocked.Exchange(ref _thrown, 0);
            return this;
        }

        public void Dispose() => _listener.Dispose();
    }

    [Theory]
    [InlineData("grainwire.room.active")]
    [InlineData("grainwire.room.command.duration")]
    [InlineData("grainwire.gateway.request.duration")]
    [InlineData(null)]
    public async Task A_listener_that_throws_when_it_is_told_of_an_instrument_does_not_stop_the_host_or_its_rooms(string? instrument)
    {
        using Refusing refusing = new Refusing(instrument).Start();
        await using TestNode node = await TestNode.StartSiloWithGateway(new TestClusterInfo(), primary: true);
        Assert.True(refusing.Thrown > 0);

        string room = $"counter/{Guid.NewGuid():N}";
        using MetricRecorder recorder = new(node.App.Services, RoomMetrics.MeterName);
        await using TestClient alice = await TestClient.ConnectAsync(node.MqttUrl, "alice");
        Assert.Equal("ok", (await alice.Join(room)).Status());
        Assert.Equal("ok", (await alice.Command(room, "add", new { amount = 1 })).Status());

        // One that could not be registered is not measured, and the others are. The active rooms are read by the
        // listener itself, which needs nothing of the room's, so they are reported in every case.
        Assert.Equal(instrument is null ? 0 : 1, recorder.Sum("grainwire.room.joins"));
        await Until(() =>
        {
            recorder.Observe();
            return recorder.Sum("grainwire.room.active") == 1;
        }, "the active room to be reported");
    }

    [Fact]
    public void Nothing_is_reported_and_nothing_throws_when_no_instrument_could_be_registered()
    {
        using Refusing refusing = new Refusing().Start();
        using RoomMetrics rooms = new(new RoomTable());
        using GatewayMetrics gateway = new();
        Assert.Equal(17, refusing.Thrown);

        Assert.False(rooms.TimesCommands);
        Assert.False(rooms.TimesSaves);
        rooms.Created("chess");
        rooms.Closed("chess");
        rooms.Joined("chess");
        rooms.Departed("chess", "kicked");
        rooms.Command("chess", "move", Outcomes.Ok, startedAt: 1);
        rooms.Saved("chess", Outcomes.Ok, startedAt: 1);
        rooms.Snapshot("chess", 1);
        rooms.Problem("chess", ProblemKind.Save);

        Assert.False(gateway.TimesRequests);
        Assert.False(gateway.CountsDroppedBatches);
        gateway.Request("chess", "command", Outcomes.Ok, arrivedAt: 1, startedAt: 2);
        gateway.RequestRefused(RefusalReasons.NotJoined);
        gateway.ConnectionRefused(RefusalReasons.BadClientId);
        gateway.ConnectionExpired();
        gateway.Delivered("chess", 1);
        gateway.BatchesDropped("chess", 1);
    }

    /// <summary>
    /// The client's counters are static, so what matters is their first use in a process. A second copy of the
    /// client's assembly, in a load context of its own, has statics that nobody has used.
    /// </summary>
    [Fact]
    public void The_first_use_of_the_clients_counters_survives_a_listener_that_throws_when_it_is_told_of_them()
    {
        AssemblyLoadContext context = new("a fresh client", isCollectible: true);
        try
        {
            Type metrics = context.LoadFromAssemblyPath(typeof(GrainWireClient).Assembly.Location)
                .GetType("GrainWire.Client.Internal.ClientMetrics", throwOnError: true)!;   // It throws, so it is never null.
            Assert.NotSame(typeof(GrainWireClient).Assembly, metrics.Assembly);

            using (Refusing refusing = new Refusing().Start())
            {
                Count(metrics);
                Assert.Equal(3, refusing.Thrown);
            }

            // The type is still usable once the listener is gone.
            Count(metrics);
        }
        finally
        {
            context.Unload();
        }
    }

    private static void Count(Type clientMetrics)
    {
        foreach (string counted in new[] { "Reconnected", "CommandResent", "Synced" })
        {
            MethodInfo? method = clientMetrics.GetMethod(counted);
            Assert.NotNull(method);
            method.Invoke(null, null);
        }
    }
}
