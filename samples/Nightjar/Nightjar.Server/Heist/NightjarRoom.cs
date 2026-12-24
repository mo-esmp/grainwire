using System.Security.Cryptography;
using GrainWire;
using NightjarSample.Contracts;

namespace NightjarSample.Server.Heist;

/// <summary>
/// One heist: two members, an agent and a hacker. The room seats them, runs the heist's clock, passes their commands to
/// the rules (<see cref="HeistGame"/>), and sends each what they may know. The commands and events are declared in
/// <see cref="INightjarRoom"/> (Nightjar.Contracts).
/// </summary>
/// <remarks>
/// Nothing runs between two moments that matter: the rules say when the next one is, and the room sets its one deadline
/// for it.
/// </remarks>
[RoomType("nightjar")]
[ImplementsContract(typeof(INightjarRoom))]
public sealed partial class NightjarRoom : RoomGrain<NightjarState>
{
    private const string Next = "next";

    /// <summary>Walks the agent to a place.</summary>
    [OnMessage("go", Roles = Sides.Agent)]
    public void Go(PlayerId player, GoRequest request) => Play(game => RejectIf(game.Go(request.X, request.Z, request.Thing)));

    /// <summary>Uses what the agent stands at.</summary>
    [OnMessage("use", Roles = Sides.Agent)]
    public UseResult Use(PlayerId player)
    {
        bool right = false;
        Play(game =>
        {
            (right, Refusal? refusal) = game.Use();
            RejectIf(refusal);
        });
        return new UseResult(right);
    }

    /// <summary>Tries the vault's lock.</summary>
    [OnMessage("unlock", Roles = Sides.Agent)]
    public UnlockResult Unlock(PlayerId player, UnlockRequest request)
    {
        bool open = false;
        Play(game =>
        {
            (open, Refusal? refusal) = game.Unlock(request.Digits);
            RejectIf(refusal);
        });
        return new UnlockResult(open);
    }

    /// <summary>Throws a switch on the desk.</summary>
    [OnMessage("flip", Roles = Sides.Hacker)]
    public void Flip(PlayerId player, FlipRequest request) => Play(game => RejectIf(game.Flip(request.Name, request.On)));

    /// <summary>Puts in a breaker, to open a shutter on the way out.</summary>
    [OnMessage("breaker", Roles = Sides.Hacker)]
    public UseResult Breaker(PlayerId player, BreakerRequest request)
    {
        bool right = false;
        Play(game =>
        {
            (right, Refusal? refusal) = game.Breaker(request.Number);
            RejectIf(refusal);
        });
        return new UseResult(right);
    }

    /// <summary>A player has read how to play. The second one's "ready" begins the heist.</summary>
    [OnMessage("ready")]
    public void Ready(PlayerId player)
    {
        if (State.Heist.Stage != Stages.Briefing)
        {
            Reject(State.Heist.Stage == Stages.Waiting ? "Your partner is not here yet." : "The heist has begun.", "not-briefing");
        }

        string side = FindMember(player)!.Role!;
        if (State.Ready.Contains(side))
        {
            return;
        }

        State.Ready.Add(side);
        BroadcastBriefing(new BriefingEvent([.. State.Ready]));
        BeginIfReady();
    }

    /// <summary>Starts a new heist once this one is over.</summary>
    [OnMessage("again")]
    public void Again()
    {
        if (State.Heist.Stage is not (Stages.Won or Stages.Lost))
        {
            Reject("The heist is not over.", "not-over");
        }

        // The clock starts anew with the codes. Nothing is due once a heist is over, so nothing is lost by it.
        if (State.PausedAt is null)
        {
            State.Epoch = Now;
        }

        Play(game => game.Begin(0, NewSeed()));
    }

    /// <summary>Tries the way out once more after the police were faster.</summary>
    [OnMessage("retry")]
    public void Retry()
    {
        if (State.Heist is not { Stage: Stages.Lost, OverAt: { } overAt })
        {
            Reject("The heist is not lost.", "not-lost");
            return;
        }

        // The time since then does not count.
        if (State.PausedAt is null)
        {
            State.Epoch = Now - TimeSpan.FromMilliseconds(overAt);
        }

        Play(game => game.Retry(overAt));
    }

    /// <summary>Reads the clock, also while it stands still.</summary>
    [OnMessage("time")]
    public TimeResult Time() => new(HasBegun ? Clock : 0);

    /// <summary>Seats the creator on the side they chose. The other seat is for who opens the link.</summary>
    protected override Task<CreateResult> OnCreate(CreateContext context)
    {
        string side = context.Options.As<CreateHeistOptions>()?.Role ?? Sides.Agent;
        if (side is not (Sides.Agent or Sides.Hacker))
        {
            return Task.FromResult(CreateResult.Deny("A side is \"agent\" or \"hacker\"."));
        }

        State.CreatorSide = side;
        return Task.FromResult(CreateResult.Allow());
    }

    /// <summary>Gives a player the free side. When it is the second, the two read how to play.</summary>
    protected override Task<JoinResult> OnJoin(JoinContext context)
    {
        if (context.IsCreator)
        {
            return Task.FromResult(JoinResult.Accept(State.CreatorSide));
        }

        if (State.Heist.Stage != Stages.Waiting)
        {
            return Task.FromResult(JoinResult.Reject("This heist has its two players."));
        }

        State.Heist.Stage = Stages.Briefing;
        BroadcastBriefing(new BriefingEvent([]));
        return Task.FromResult(JoinResult.Accept(Sides.Other(State.CreatorSide)));
    }

    /// <summary>Stops the clock while a player is away, and starts it again when both are here.</summary>
    protected override Task OnPresenceChanged(PlayerId player, PresenceStatus status)
    {
        if (!HasBegun)
        {
            // Both were ready, and one had dropped before the other was.
            BeginIfReady();
            return Task.CompletedTask;
        }

        bool complete = IsComplete;
        if (!complete && State.PausedAt is null)
        {
            // What was due before the connection went has still happened.
            Play(static _ => { });
            State.PausedAt = Clock;
            CancelSchedule(Next);
            BroadcastPaused(new PausedEvent(Clock));
        }
        else if (complete && State.PausedAt is { } pausedAt)
        {
            State.Epoch = Now - TimeSpan.FromMilliseconds(pausedAt);
            State.PausedAt = null;
            foreach (RoomMember member in Members)
            {
                SendSceneTo(member.Player, ViewFor(member.Role));
            }

            SetDeadline(new HeistGame(State.Heist));
        }

        return Task.CompletedTask;
    }

    /// <summary>The heist needs both: when one has been away for the grace period, it is over.</summary>
    protected override Task OnPlayerLeft(PlayerId player, LeaveReason reason)
    {
        if (State.Heist.Stage != Stages.Waiting)
        {
            CloseRoom("Your partner has left. The heist is over.");
        }

        return Task.CompletedTask;
    }

    /// <summary>Something in the heist is due.</summary>
    protected override Task OnDeadline(string name)
    {
        if (name == Next && State.PausedAt is null)
        {
            Play(static _ => { });
        }

        return Task.CompletedTask;
    }

    /// <summary>The heist as this player can know it.</summary>
    protected override object GetSnapshot(PlayerId viewer) => ViewFor(FindMember(viewer)?.Role);

    /// <summary>The heist's clock: milliseconds of play since it began.</summary>
    private long Clock => State.PausedAt ?? Math.Max(0, (long)(Now - State.Epoch).TotalMilliseconds);

    private bool HasBegun => State.Heist.Stage is not (Stages.Waiting or Stages.Briefing);

    private bool IsComplete => Members.Count(member => member.IsOnline) == 2;

    /// <summary>Begins the heist when both have read how to play and both are here.</summary>
    private void BeginIfReady()
    {
        if (State.Heist.Stage == Stages.Briefing && State.Ready.Count == 2 && IsComplete)
        {
            State.Epoch = Now;
            Play(game => game.Begin(0, NewSeed()));
        }
    }

    private HeistView ViewFor(string? side)
    {
        HeistView view = new HeistGame(State.Heist).View(side, HasBegun ? Clock : 0, State.PausedAt is not null);
        return view.Stage == Stages.Briefing ? view with { Ready = [.. State.Ready] } : view;
    }

    /// <summary>
    /// Brings the heist up to now, does something in it, tells the players what came of it, and sets the deadline for
    /// what comes next. A refusal undoes all of it; what was due then happens at the deadline that is still set.
    /// </summary>
    private void Play(Action<HeistGame> act)
    {
        if (State.PausedAt is not null)
        {
            Reject("The heist is paused until your partner is back.", "paused");
        }

        HeistGame game = new(State.Heist);
        game.Advance(Clock);
        act(game);
        foreach (Notice notice in game.Notices)
        {
            Send(notice);
        }

        SetDeadline(game);
    }

    private void SetDeadline(HeistGame game)
    {
        if (game.NextMoment() is { } next)
        {
            Schedule(Next, State.Epoch + TimeSpan.FromMilliseconds(next));
        }
        else
        {
            CancelSchedule(Next);
        }
    }

    private void Send(Notice notice)
    {
        if (notice.Side is null)
        {
            switch (notice.Data)
            {
                case Walk agent: BroadcastAgent(agent); break;
                case SwitchedEvent switched: BroadcastSwitched(switched); break;
                case AlarmView alarm: BroadcastAlarm(alarm); break;
                case DoneEvent done: BroadcastDone(done); break;
                case EscapeView escape: BroadcastEscape(escape); break;
                case OverEvent over: BroadcastOver(over); break;
                default: throw new InvalidOperationException($"{notice.Data.GetType().Name} is not for both players.");
            }

            return;
        }

        // Nobody has the side while its player is joining: their first snapshot has everything.
        if (Members.FirstOrDefault(member => member.Role == notice.Side) is not { Player: PlayerId player })
        {
            return;
        }

        switch (notice.Data)
        {
            case HeistView scene: SendSceneTo(player, scene); break;
            case GuardEvent guard: SendGuardTo(player, guard); break;
            case Suspicion suspicion: SendSuspicionTo(player, suspicion); break;
            case RadioEvent radio: SendRadioTo(player, radio); break;
            case HandsView hands: SendHandsTo(player, hands); break;
            default: throw new InvalidOperationException($"{notice.Data.GetType().Name} is not for one player.");
        }
    }

    private void RejectIf(Refusal? refusal)
    {
        if (refusal is not null)
        {
            Reject(refusal.Reason, refusal.Code);
        }
    }

    // Not guessable: whoever could work out the seed would know the codes.
    private static ulong NewSeed() => BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(sizeof(ulong)));
}

/// <summary>The room's state: the heist, its clock and the seats.</summary>
[GenerateSerializer]
public sealed class NightjarState
{
    /// <summary>The side the creator sits on.</summary>
    [Id(0)] public string CreatorSide { get; set; } = Sides.Agent;

    /// <summary>When the heist's clock would have read zero. A pause moves it on, so that nothing in the heist has to change.</summary>
    [Id(1)] public DateTimeOffset Epoch { get; set; }

    /// <summary>What the clock reads while a player is away and it stands still, or null.</summary>
    [Id(2)] public long? PausedAt { get; set; }

    /// <summary>The heist.</summary>
    [Id(3)] public HeistState Heist { get; set; } = new();

    /// <summary>The sides that have read how to play.</summary>
    [Id(4)] public List<string> Ready { get; set; } = [];
}
