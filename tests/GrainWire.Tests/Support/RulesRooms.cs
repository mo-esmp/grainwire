using GrainWire.Rules;

namespace GrainWire.Tests.Support;

// The rules rooms of the shared cluster. Not in TestRooms.cs: the test host compiles that file and does not reference
// GrainWire.Rules. Every room type calls ScriptedRulesService, scripted per room id.

[RoomType("rules")]
public sealed class RulesTestRoom : RulesRoomGrain;

[RoomType("rules-none")]
public sealed class TrustingRulesRoom : RulesRoomGrain;

[RoomType("rules-presence")]
public sealed class PresenceRulesTestRoom : PresenceRulesRoomGrain;

[RoomType("rules-members")]
public sealed class MembersRulesRoom : RulesRoomGrain;

[RoomType("rules-grace")]
public sealed class ShortGraceRulesRoom : RulesRoomGrain;

[RoomType("rules-pair")]
public sealed class PairRulesRoom : RulesRoomGrain;

[RoomType("rules-quick")]
public sealed class QuickRulesRoom : RulesRoomGrain;

[RoomType("rules-busy")]
public sealed class BusyRulesRoom : RulesRoomGrain;

[RoomType("rules-signed")]
public sealed class SignedRulesRoom : RulesRoomGrain;

[RoomType("prules")]
public sealed class PersistentRulesRoom : RulesRoomGrain
{
    /// <summary>Lets a test make the room deactivate, so that the next call runs on an activation loaded from storage.</summary>
    [OnMessage("deactivate")]
    public void Deactivate() => DeactivateOnIdle();
}

[RoomType("prules-none")]
public sealed class PersistentTrustingRulesRoom : RulesRoomGrain;

public static class RulesRooms
{
    public const string Secret = "a-shared-secret-of-at-least-32-characters";

    /// <summary>The time a quick room's call may take.</summary>
    public static readonly TimeSpan QuickTimeout = TimeSpan.FromSeconds(1);

    public static void Configure(GrainWireSiloBuilder gw)
    {
        gw.ConfigureRoom("rules-none", o => o.Rollback = RollbackMode.None)
            .ConfigureRoom("rules-presence", o => o.GracePeriod = TimeSpan.FromMilliseconds(500))
            .ConfigureRoom("rules-grace", o => o.GracePeriod = TimeSpan.FromMilliseconds(300))
            .ConfigureRoom("rules-pair", o =>
            {
                o.MaxMembers = 2;
                o.GracePeriod = TimeSpan.FromMilliseconds(300);
            })
            .ConfigureRoom("prules", o =>
            {
                o.StorageProvider = TestSilo.Storage;
                o.GracePeriod = TimeSpan.FromMilliseconds(300);
            })
            .ConfigureRoom("prules-none", o =>
            {
                o.StorageProvider = TestSilo.Storage;
                o.Rollback = RollbackMode.None;
            });

        Add(gw, "rules");
        Add(gw, "rules-none");
        Add(gw, "rules-presence");
        Add(gw, "rules-members", o => o.SendMembers = true);
        Add(gw, "rules-grace");
        Add(gw, "rules-pair");
        Add(gw, "rules-quick", o =>
        {
            o.Timeout = QuickTimeout;
            o.MaxStateBytes = 64;
            o.MaxDecisionBytes = 2048;
        });
        Add(gw, "rules-busy", o =>
        {
            o.MaxConcurrentCalls = 1;
            o.MaxWaitingCalls = 1;
            o.Timeout = TimeSpan.FromSeconds(10);
        });
        Add(gw, "rules-signed", o => o.SigningSecret = Secret);
        Add(gw, "prules");
        Add(gw, "prules-none");
    }

    private static void Add(GrainWireSiloBuilder gw, string roomType, Action<RulesOptions>? more = null) =>
        gw.AddRules(roomType, o =>
        {
            o.Url = new Uri("http://rules.test/decide");
            o.HandlerFactory = _ => new ScriptedRulesService();
            more?.Invoke(o);
        });
}
