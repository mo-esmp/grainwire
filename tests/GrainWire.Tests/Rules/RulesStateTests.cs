using System.Text;
using System.Text.Json;
using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Storage;
using GrainWire.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Orleans.Storage;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// What a rules room stores: the copy before every operation is the same object, any storage serializer writes and
/// reads it, and the dashboard shows it as JSON.
/// </summary>
[Collection(ClusterCollection.Name)]
public sealed class RulesStateTests(ClusterFixture fixture)
{
    private static RulesRoomState Sample() => new()
    {
        State = """{"board":"rnbqkbnr"}"""u8.ToArray(),
        Views = [new RulesView { Player = "alice", Json = """{"hand":[1,2]}"""u8.ToArray() }],
        StateIsPublicView = true,
        ClockField = "serverNow",
        Departures = [new RulesDeparture { Player = "bob", Reason = "grace-expired" }],
    };

    /// <summary>
    /// A record as a room saves it, with everything a rules room can store. The bytes need not be ASCII, and a player
    /// id can be a name that Orleans' JSON storage serializer would read as its own if it were a property name.
    /// </summary>
    private static RoomRecord<RulesRoomState> Record() => new()
    {
        Exists = true,
        Incarnation = "r1",
        State = Sample() with
        {
            State = """{"board":"\u265e ♞ \"quoted\""}"""u8.ToArray(),
            Views =
            [
                new RulesView { Player = "alice", Json = """{"hand":[1, 2]}"""u8.ToArray() },
                new RulesView { Player = "*", Json = "[]"u8.ToArray() },
                new RulesView { Player = "$type", Json = """{"hand":[3]}"""u8.ToArray() },
                new RulesView { Player = "$id", Json = "7"u8.ToArray() },
            ],
            Departures =
            [
                new RulesDeparture { Player = "bob", Reason = "grace-expired" },
                new RulesDeparture { Player = "carol", Reason = "removed" },
            ],
        },
    };

    private static void AssertSame(RoomRecord<RulesRoomState> expected, RoomRecord<RulesRoomState>? back)
    {
        Assert.NotNull(back);
        Assert.True(back.Exists);
        Assert.Equal(expected.Incarnation, back.Incarnation);
        Assert.Equal(expected.State.State, back.State.State);
        Assert.NotNull(back.State.Views);
        // Not null: every record these tests store has views.
        RulesView[] views = expected.State.Views!;
        Assert.Equal(views.Select(v => v.Player), back.State.Views.Select(v => v.Player));
        Assert.Equal(views.Select(v => v.Json), back.State.Views.Select(v => v.Json));
        Assert.True(back.State.StateIsPublicView);
        Assert.Equal("serverNow", back.State.ClockField);
        Assert.Equal(expected.State.Departures, back.State.Departures);
    }

    [Fact]
    public void The_rollback_copy_is_the_same_object()
    {
        DeepCopier copier = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<DeepCopier>();
        RulesRoomState state = Sample();

        // Never changed in place, so nothing of it is copied: not the state, the views or the departures.
        Assert.Same(state, copier.Copy(state));
    }

    [Fact]
    public void The_stored_record_round_trips_through_Orleans_binary_serializer()
    {
        Serializer serializer = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<Serializer>();
        RoomRecord<RulesRoomState> record = Record();
        AssertSame(record, serializer.Deserialize<RoomRecord<RulesRoomState>>(serializer.SerializeToArray(record)));
    }

    [Fact]
    public void The_stored_record_round_trips_through_System_Text_Json()
    {
        RoomRecord<RulesRoomState> record = Record();
        AssertSame(record, JsonSerializer.Deserialize<RoomRecord<RulesRoomState>>(JsonSerializer.Serialize(record)));
    }

    [Fact]
    public void The_stored_record_round_trips_through_Orleans_JSON_storage_serializer()
    {
        // Built on Newtonsoft.Json: what Orleans' storage providers write with unless told otherwise.
        IGrainStorageSerializer serializer = fixture.Cluster.GetSiloServiceProvider().GetRequiredService<IGrainStorageSerializer>();
        Assert.IsType<JsonGrainStorageSerializer>(serializer);
        RoomRecord<RulesRoomState> record = Record();
        AssertSame(record, serializer.Deserialize<RoomRecord<RulesRoomState>>(serializer.Serialize(record)));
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
