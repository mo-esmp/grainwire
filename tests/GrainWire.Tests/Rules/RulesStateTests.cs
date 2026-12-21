using System.Text;
using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;

namespace GrainWire.Tests.RulesBridge;

/// <summary>What a rules room stores: the copy before every operation shares it, and the dashboard shows it as JSON.</summary>
[Collection(ClusterCollection.Name)]
public sealed class RulesStateTests(ClusterFixture fixture)
{
    private static RulesRoomState Sample() => new()
    {
        State = """{"board":"rnbqkbnr"}"""u8.ToArray(),
        Views = new RulesViews
        {
            ByViewer = new(StringComparer.Ordinal) { ["alice"] = """{"hand":[1,2]}"""u8.ToArray() },
            StateIsPublicView = true,
            ClockField = "serverNow",
        },
        Departures = [new PendingDeparture("bob", "grace-expired")],
    };

    [Fact]
    public void The_rollback_copy_shares_the_state_the_views_and_the_departures()
    {
        DeepCopier copier = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<DeepCopier>();
        RulesRoomState state = Sample();

        RulesRoomState copy = copier.Copy(state);

        Assert.NotSame(state, copy);
        Assert.Same(state.State, copy.State);
        Assert.Same(state.Views, copy.Views);
        Assert.Same(state.Departures, copy.Departures);
    }

    [Fact]
    public void The_stored_state_round_trips_through_the_serializer_of_storage()
    {
        Serializer serializer = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<Serializer>();
        RulesRoomState? back = serializer.Deserialize<RulesRoomState>(serializer.SerializeToArray(Sample()));
        Assert.NotNull(back);

        Assert.Equal("""{"board":"rnbqkbnr"}""", Encoding.UTF8.GetString(back.State!));
        Assert.Equal("""{"hand":[1,2]}""", Encoding.UTF8.GetString(back.Views!.ByViewer["alice"]));
        Assert.True(back.Views.StateIsPublicView);
        Assert.Equal("serverNow", back.Views.ClockField);
        Assert.Equal(new PendingDeparture("bob", "grace-expired"), Assert.Single(back.Departures!));
    }

    [Fact]
    public void The_dashboard_shows_the_state_and_the_views_as_JSON()
    {
        byte[] json = new JsonRoomSerializer().Serialize(RulesInspection.Of(Sample()))!;
        Assert.Equal(
            """{"state":{"board":"rnbqkbnr"},"views":{"alice":{"hand":[1,2]}},"stateIsPublicView":true,"clockField":"serverNow","pendingDepartures":[{"player":"bob","reason":"grace-expired"}]}""",
            Encoding.UTF8.GetString(json));

        byte[] empty = new JsonRoomSerializer().Serialize(RulesInspection.Of(new RulesRoomState()))!;
        Assert.Equal("""{"state":null,"views":null,"stateIsPublicView":false,"clockField":null,"pendingDepartures":[]}""", Encoding.UTF8.GetString(empty));
    }
}
