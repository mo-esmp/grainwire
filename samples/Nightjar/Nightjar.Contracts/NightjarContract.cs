using GrainWire;

namespace NightjarSample.Contracts;

// What travels between a heist's room and its two browsers, declared once. The room and the page both work from this
// file: a name or a shape that does not match it fails their build. On the wire these are JSON with camelCase names.
//
// Times are on the heist's own clock: milliseconds of play since the two started, which stand still while the heist is
// paused. Places are metres on the floor, from the middle of the gallery: x to the east, z to the south. Directions are
// radians, 0 to the south and a quarter turn to the east.

/// <summary>
/// One heist: an agent in the gallery and a hacker at the desk.
/// </summary>
/// <remarks>
/// Each player is told only what their side can know. The events that are not for both say so.
/// </remarks>
[RoomContract("nightjar", View = typeof(HeistView))]
public interface INightjarRoom
{
    /// <summary>
    /// Walks to a place in the gallery. Only the agent may send it.
    /// </summary>
    [RoomCommand("go")]
    Task Go(GoRequest request);

    /// <summary>
    /// Tries three digits on the vault's lock, standing at it. A wrong try makes a noise. Only the agent may send it.
    /// </summary>
    [RoomCommand("unlock")]
    Task<UnlockResult> Unlock(UnlockRequest request);

    /// <summary>
    /// Throws a switch on the desk. Only the hacker may send it.
    /// </summary>
    [RoomCommand("flip")]
    Task Flip(FlipRequest request);

    /// <summary>
    /// Says that the player has read how to play. The heist begins when both have.
    /// </summary>
    [RoomCommand("ready")]
    Task Ready();

    /// <summary>
    /// Starts a new heist with new codes, once the vault is open.
    /// </summary>
    [RoomCommand("again")]
    Task Again();

    /// <summary>
    /// Reads the heist's clock. A browser asks now and then, and sets its own by the quickest answer.
    /// </summary>
    [RoomCommand("time")]
    Task<TimeResult> Time();

    /// <summary>
    /// Everything the player can know, from the start: sent when the heist begins, begins again, or goes on after a
    /// pause. Each player gets their own.
    /// </summary>
    [RoomEvent("scene")]
    void Scene(HeistView data);

    /// <summary>
    /// The agent sets off, or stops.
    /// </summary>
    [RoomEvent("agent")]
    void Agent(Walk data);

    /// <summary>
    /// The guard does the next thing on the round. The hacker gets every one. The agent gets those in the gallery only,
    /// and one with no walk when the guard has left it.
    /// </summary>
    [RoomEvent("guard")]
    void Guard(GuardEvent data);

    /// <summary>
    /// A switch was thrown, or fell back.
    /// </summary>
    [RoomEvent("switched")]
    void Switched(SwitchedEvent data);

    /// <summary>
    /// How suspicious the guards are, and where that is heading. For the hacker.
    /// </summary>
    [RoomEvent("suspicion")]
    void Suspicion(Suspicion data);

    /// <summary>
    /// The guard said something on the radio. For the hacker.
    /// </summary>
    [RoomEvent("radio")]
    void Radio(RadioEvent data);

    /// <summary>
    /// The agent stands at the vault and reads the lock. For the agent.
    /// </summary>
    [RoomEvent("lock")]
    void Lock(LockEvent data);

    /// <summary>
    /// The second player is here, or one of the two is ready: who is ready so far.
    /// </summary>
    [RoomEvent("briefing")]
    void Briefing(BriefingEvent data);

    /// <summary>
    /// The alarm went off. The two start again from the gallery's door when it is over.
    /// </summary>
    [RoomEvent("alarm")]
    void Alarm(AlarmView data);

    /// <summary>
    /// The vault is open: the two have done it.
    /// </summary>
    [RoomEvent("opened")]
    void Opened(OpenedEvent data);

    /// <summary>
    /// A player's connection is gone and the heist stands still. It goes on, with a <c>scene</c>, when they are back.
    /// </summary>
    [RoomEvent("paused")]
    void Paused(PausedEvent data);
}

/// <summary>
/// The whole heist as one player can know it: in a snapshot, and in a <c>scene</c>.
/// </summary>
/// <param name="Stage">"waiting", "briefing", "playing", "alarm" or "open".</param>
/// <param name="Clock">The heist's clock when the server made this.</param>
/// <param name="Paused">True while the clock stands still because a player is away.</param>
/// <param name="Agent">Where the agent is and goes.</param>
/// <param name="Guard">What the guard does now. For the agent it is null while the guard is out of the gallery.</param>
/// <param name="Camera">How the camera in the gallery turns.</param>
/// <param name="Sight">How far the guard and the camera see.</param>
/// <param name="Loop">The camera plays a loop and sees nothing.</param>
/// <param name="Door">The door to the corridor is locked.</param>
/// <param name="Lights">The gallery's lights are on.</param>
/// <param name="Tries">How many times the alarm has gone off in this heist.</param>
/// <param name="Alarm">The alarm that is going now, or null.</param>
/// <param name="OpenedAt">When the vault was opened, or null.</param>
/// <param name="Lock">The symbols on the lock. For the agent only, once they have stood at it.</param>
/// <param name="Desk">What is on the hacker's desk. For the hacker only.</param>
/// <param name="Ready">The sides that are ready to begin, while the two read how to play. Else null.</param>
public sealed record HeistView(
    string Stage,
    long Clock,
    bool Paused,
    Walk Agent,
    Walk? Guard,
    CameraView Camera,
    SightView Sight,
    SwitchView Loop,
    SwitchView Door,
    SwitchView Lights,
    int Tries,
    AlarmView? Alarm,
    long? OpenedAt,
    IReadOnlyList<string>? Lock,
    DeskView? Desk,
    IReadOnlyList<string>? Ready = null);

/// <summary>
/// The two read how to play.
/// </summary>
/// <param name="Ready">The sides that are ready to begin.</param>
public sealed record BriefingEvent(IReadOnlyList<string> Ready);

/// <summary>
/// What only the hacker has.
/// </summary>
/// <param name="Note">The note that turns symbols into digits.</param>
/// <param name="Suspicion">How suspicious the guards are.</param>
/// <param name="Radio">The last thing the guard said.</param>
public sealed record DeskView(IReadOnlyList<NoteLine> Note, Suspicion Suspicion, string Radio);

/// <summary>
/// A line of the note: the digit a symbol stands for tonight.
/// </summary>
public sealed record NoteLine(string Symbol, int Digit);

/// <summary>
/// A place on the floor.
/// </summary>
public sealed record Spot(double X, double Z);

/// <summary>
/// What someone does from a moment on: walk along a path at a steady pace, or stand still. A browser works out from it
/// where they are at any moment, so a walk is sent once and not every step of it.
/// </summary>
/// <param name="Path">The corners of the path, the first where it starts. One alone means standing there.</param>
/// <param name="Pace">Metres a second. Zero when standing.</param>
/// <param name="At">When it starts.</param>
/// <param name="From">The direction they face when it starts. They turn from it to the first leg, or to <paramref name="Facing"/>.</param>
/// <param name="Facing">The direction they turn to when standing.</param>
/// <param name="Sway">How far they look to each side while they do it.</param>
public sealed record Walk(IReadOnlyList<Spot> Path, double Pace, long At, double From, double Facing, double Sway);

/// <summary>
/// How the camera turns: at time t in seconds it points to Middle + Swing * sin(Rate * t + Phase).
/// </summary>
/// <param name="Middle">The middle of its turn.</param>
/// <param name="Swing">How far it turns to each side.</param>
/// <param name="Rate">How fast it turns.</param>
/// <param name="Phase">Where it began, another one in every heist.</param>
public sealed record CameraView(double Middle, double Swing, double Rate, double Phase);

/// <summary>
/// How far they see, for the cones on the hacker's map.
/// </summary>
/// <param name="GuardAngle">Half the angle of the guard's sight.</param>
/// <param name="GuardReach">How far the guard sees with the lights on.</param>
/// <param name="GuardReachDark">How far the guard sees with the lights off.</param>
/// <param name="CameraAngle">Half the angle of the camera's beam.</param>
public sealed record SightView(double GuardAngle, double GuardReach, double GuardReachDark, double CameraAngle);

/// <summary>
/// A switch on the desk.
/// </summary>
/// <param name="On">Whether it is on.</param>
/// <param name="Until">When a loop that runs ends, or when one that has ended can be started again. Null for the others.</param>
public sealed record SwitchView(bool On, long? Until);

/// <summary>
/// How suspicious the guards are: from <paramref name="Value"/> at <paramref name="At"/>, towards
/// <paramref name="Toward"/> at a steady rate. At 1 the alarm goes off.
/// </summary>
/// <param name="Value">0 is calm, 1 is certain.</param>
/// <param name="Toward">Where it is heading.</param>
/// <param name="Rate">How much it changes in a second.</param>
/// <param name="At">When it had that value.</param>
/// <param name="Cause">"guard", "camera" or "door" while something makes it rise, else "calm".</param>
public sealed record Suspicion(double Value, double Toward, double Rate, long At, string Cause);

/// <summary>
/// An alarm.
/// </summary>
/// <param name="Cause">"guard", "camera", "door" or "lock".</param>
/// <param name="At">When it went off.</param>
/// <param name="Until">When the two start again.</param>
public sealed record AlarmView(string Cause, long At, long Until);

/// <summary>
/// The payload of <c>go</c>. A place that is not on the free floor becomes the nearest one that is.
/// </summary>
public sealed record GoRequest(double X, double Z);

/// <summary>
/// The payload of <c>unlock</c>: three digits, from left to right.
/// </summary>
public sealed record UnlockRequest(IReadOnlyList<int> Digits);

/// <summary>What the heist's clock reads.</summary>
/// <param name="Clock">Milliseconds of play since the heist began.</param>
public sealed record TimeResult(long Clock);

/// <summary>
/// Whether the vault opened.
/// </summary>
public sealed record UnlockResult(bool Open);

/// <summary>
/// The payload of <c>flip</c>.
/// </summary>
/// <param name="Name">"loop", "door" or "lights".</param>
/// <param name="On">Which way.</param>
public sealed record FlipRequest(string Name, bool On);

/// <summary>
/// What the guard does now, or null when the agent can no longer see it.
/// </summary>
public sealed record GuardEvent(Walk? Walk);

/// <summary>
/// A switch was thrown, or fell back.
/// </summary>
public sealed record SwitchedEvent(string Name, bool On, long? Until, long At);

/// <summary>
/// The guard on the radio.
/// </summary>
public sealed record RadioEvent(string Text, long At);

/// <summary>
/// The symbols on the lock, from left to right.
/// </summary>
public sealed record LockEvent(IReadOnlyList<string> Symbols);

/// <summary>
/// The vault is open.
/// </summary>
public sealed record OpenedEvent(long At);

/// <summary>
/// The heist stands still.
/// </summary>
public sealed record PausedEvent(long At);

/// <summary>
/// The options sent when a heist is created.
/// </summary>
/// <param name="Role">The side the creator takes: "agent" or "hacker". The other is for who opens the link.</param>
public sealed record CreateHeistOptions(string? Role);

/// <summary>
/// The names of the two sides.
/// </summary>
public static class Sides
{
    public const string Agent = "agent";
    public const string Hacker = "hacker";

    public static string Other(string side) => side == Agent ? Hacker : Agent;
}

/// <summary>
/// The names of the stages of a heist.
/// </summary>
public static class Stages
{
    public const string Waiting = "waiting";

    /// <summary>
    /// Both are here and read how to play. The clock has not started.
    /// </summary>
    public const string Briefing = "briefing";
    public const string Playing = "playing";
    public const string Alarm = "alarm";
    public const string Open = "open";
}

/// <summary>
/// The names of the switches on the desk.
/// </summary>
public static class Switches
{
    public const string Loop = "loop";
    public const string Door = "door";
    public const string Lights = "lights";
}

/// <summary>
/// What makes the guards suspicious.
/// </summary>
public static class Causes
{
    public const string Calm = "calm";
    public const string Guard = "guard";
    public const string Camera = "camera";
    public const string Door = "door";
    public const string Lock = "lock";
}
