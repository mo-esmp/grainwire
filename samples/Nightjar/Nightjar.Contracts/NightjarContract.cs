using GrainWire;

namespace NightjarSample.Contracts;

// What travels between a heist's room and its two browsers, declared once. The room and the page both work from this
// file: a name or a shape that does not match it fails their build. On the wire these are JSON with camelCase names.
//
// Times are on the heist's own clock: milliseconds of play since the two started, which stand still while the heist is
// paused. Places are metres on the floor, from the middle of the gallery: x to the east, z to the south. Directions are
// radians, 0 to the south and a quarter turn to the east.

/// <summary>
/// One heist: an agent in the museum and a hacker at the desk.
/// </summary>
/// <remarks>
/// Each player is told only what their side can know. The events that are not for both say so.
/// </remarks>
[RoomContract("nightjar", View = typeof(HeistView))]
public interface INightjarRoom
{
    /// <summary>
    /// Walks to a place, or up to a thing. Only the agent may send it.
    /// </summary>
    [RoomCommand("go")]
    Task Go(GoRequest request);

    /// <summary>
    /// Uses what the agent stands at: searches a coat, looks behind a painting, takes the Lark. Only the agent may send it.
    /// </summary>
    [RoomCommand("use")]
    Task<UseResult> Use();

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
    /// Puts in one of the eight breakers, which opens the next shutter if it is the one with the shutter's two symbols. Only
    /// the hacker may send it, on the way out.
    /// </summary>
    [RoomCommand("breaker")]
    Task<UseResult> Breaker(BreakerRequest request);

    /// <summary>
    /// Says that the player has read how to play. The heist begins when both have.
    /// </summary>
    [RoomCommand("ready")]
    Task Ready();

    /// <summary>
    /// Starts a new heist with new codes, once this one is over.
    /// </summary>
    [RoomCommand("again")]
    Task Again();

    /// <summary>
    /// Tries the way out once more after it was lost, from the vault and with other breakers.
    /// </summary>
    [RoomCommand("retry")]
    Task Retry();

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
    /// A guard does the next thing on the round. The hacker gets every one. The agent gets those in the room they are in,
    /// and one with no walk when the two are no longer in one room.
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
    /// The agent came to a thing, or knows more about it. For the agent.
    /// </summary>
    [RoomEvent("hands")]
    void Hands(HandsView data);

    /// <summary>
    /// The two got one step further.
    /// </summary>
    [RoomEvent("done")]
    void Done(DoneEvent data);

    /// <summary>
    /// On the way out a shutter opened, or the breakers jammed.
    /// </summary>
    [RoomEvent("escape")]
    void Escape(EscapeView data);

    /// <summary>
    /// The second player is here, or one of the two is ready: who is ready so far.
    /// </summary>
    [RoomEvent("briefing")]
    void Briefing(BriefingEvent data);

    /// <summary>
    /// The alarm went off. The two start again from the door of the same room when it is over.
    /// </summary>
    [RoomEvent("alarm")]
    void Alarm(AlarmView data);

    /// <summary>
    /// The heist is over: they got out with the Lark, or the police were faster.
    /// </summary>
    [RoomEvent("over")]
    void Over(OverEvent data);

    /// <summary>
    /// A player's connection is gone and the heist stands still. It goes on, with a <c>scene</c>, when they are back.
    /// </summary>
    [RoomEvent("paused")]
    void Paused(PausedEvent data);
}

/// <summary>
/// The whole heist as one player can know it: in a snapshot, and in a <c>scene</c>.
/// </summary>
/// <param name="Stage">One of <see cref="Stages"/>.</param>
/// <param name="Clock">The heist's clock when the server made this.</param>
/// <param name="Paused">True while the clock stands still because a player is away.</param>
/// <param name="Agent">Where the agent is and goes.</param>
/// <param name="Guards">What the guards do now. The agent gets those in the same room only.</param>
/// <param name="Camera">How the camera in the gallery turns.</param>
/// <param name="Sight">How far the guards and the camera see.</param>
/// <param name="Loop">The camera plays a loop and sees nothing.</param>
/// <param name="Door">The door from the corridor to the gallery is locked.</param>
/// <param name="Lights">The gallery's lights are on.</param>
/// <param name="Hall">The hall's lights are on.</param>
/// <param name="Done">What the two have done so far: some of <see cref="Steps"/>, in order.</param>
/// <param name="Tries">How many times the alarm has gone off in this heist.</param>
/// <param name="Alarm">The alarm that is going now, or null.</param>
/// <param name="Escape">The way out, once the Lark is taken. Else null.</param>
/// <param name="OverAt">When the heist was won or lost, or null.</param>
/// <param name="Hands">What only the agent sees and knows. For the agent only.</param>
/// <param name="Desk">What is on the hacker's desk. For the hacker only.</param>
/// <param name="Ready">The sides that are ready to begin, while the two read how to play. Else null.</param>
public sealed record HeistView(
    string Stage,
    long Clock,
    bool Paused,
    Walk Agent,
    IReadOnlyList<GuardEvent> Guards,
    CameraView Camera,
    SightView Sight,
    SwitchView Loop,
    SwitchView Door,
    SwitchView Lights,
    SwitchView Hall,
    IReadOnlyList<string> Done,
    int Tries,
    AlarmView? Alarm,
    EscapeView? Escape,
    long? OverAt,
    HandsView? Hands,
    DeskView? Desk,
    IReadOnlyList<string>? Ready = null);

/// <summary>
/// What only the agent sees and knows.
/// </summary>
/// <param name="Tickets">The numbers on the eight coats, in the order of <see cref="Things.Coat"/>.</param>
/// <param name="Pictures">The four paintings as they hang, in the order of <see cref="Things.Picture"/>.</param>
/// <param name="Memo">Whose coat has the key card, once the agent has read the memo.</param>
/// <param name="Symbols">The three symbols behind the fake painting, once the agent has found them.</param>
/// <param name="At">The thing the agent stands at: one of <see cref="Things"/>, or null.</param>
/// <param name="Plate">The two symbols on the shutter the agent stands at, or null.</param>
public sealed record HandsView(
    IReadOnlyList<int> Tickets,
    IReadOnlyList<PictureView> Pictures,
    string? Memo,
    IReadOnlyList<string>? Symbols,
    string? At,
    IReadOnlyList<string>? Plate);

/// <summary>
/// A painting, by what is on it.
/// </summary>
/// <param name="Name">"harbour", "lady", "hills" or "fruit".</param>
/// <param name="Details">Three details, each 0, 1 or 2. What they mean depends on the painting.</param>
public sealed record PictureView(string Name, IReadOnlyList<int> Details);

/// <summary>
/// The two read how to play.
/// </summary>
/// <param name="Ready">The sides that are ready to begin.</param>
public sealed record BriefingEvent(IReadOnlyList<string> Ready);

/// <summary>
/// What only the hacker has.
/// </summary>
/// <param name="Book">The cloakroom's book: whose coat has which number.</param>
/// <param name="Catalogue">The four paintings as they should be.</param>
/// <param name="Note">The note that turns symbols into digits.</param>
/// <param name="Breakers">The eight breakers of the shutters, each with its two symbols, once the Lark is taken. Else null.</param>
/// <param name="Suspicion">How suspicious the guards are.</param>
/// <param name="Radio">The last thing a guard said.</param>
public sealed record DeskView(
    IReadOnlyList<BookLine> Book,
    IReadOnlyList<PictureView> Catalogue,
    IReadOnlyList<NoteLine> Note,
    IReadOnlyList<IReadOnlyList<string>>? Breakers,
    Suspicion Suspicion,
    string Radio);

/// <summary>
/// A line of the cloakroom's book.
/// </summary>
public sealed record BookLine(string Name, int Ticket);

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
/// <param name="GuardAngle">Half the angle of a guard's sight.</param>
/// <param name="GuardReach">How far a guard sees with the lights on.</param>
/// <param name="GuardReachDark">How far a guard sees with the lights off.</param>
/// <param name="CameraAngle">Half the angle of the camera's beam.</param>
public sealed record SightView(double GuardAngle, double GuardReach, double GuardReachDark, double CameraAngle);

/// <summary>
/// A switch on the desk.
/// </summary>
/// <param name="On">Whether it is on.</param>
/// <param name="Until">
/// When a loop ends or the lights come back, or when that can be done again. Null when it can be, and for the door.
/// </param>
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
/// <param name="Cause">One of <see cref="Causes"/>.</param>
/// <param name="At">When it went off.</param>
/// <param name="Until">When the two start again.</param>
public sealed record AlarmView(string Cause, long At, long Until);

/// <summary>
/// The way out with the Lark, against the clock.
/// </summary>
/// <param name="At">When the Lark was taken.</param>
/// <param name="Until">When the police are here.</param>
/// <param name="Open">How many of the four shutters are open.</param>
/// <param name="JamUntil">When the breakers work again after a wrong one, or null.</param>
public sealed record EscapeView(long At, long Until, int Open, long? JamUntil);

/// <summary>
/// The payload of <c>go</c>. A place that is not on the free floor becomes the nearest one the agent can get to.
/// </summary>
/// <param name="X">Where to, when it is a place.</param>
/// <param name="Z">Where to, when it is a place.</param>
/// <param name="Thing">One of <see cref="Things"/>, to walk up to it. The place does not count then.</param>
public sealed record GoRequest(double X, double Z, string? Thing = null);

/// <summary>
/// Whether it was the right one.
/// </summary>
public sealed record UseResult(bool Right);

/// <summary>
/// The payload of <c>breaker</c>: its place in the row, from 0 to 7.
/// </summary>
public sealed record BreakerRequest(int Number);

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
/// <param name="Name">One of <see cref="Switches"/>.</param>
/// <param name="On">Which way.</param>
public sealed record FlipRequest(string Name, bool On);

/// <summary>
/// What a guard does now.
/// </summary>
/// <param name="Post">Which guard: 2 has the gallery, 3 the hall.</param>
/// <param name="Walk">Null when the agent can no longer see the guard.</param>
public sealed record GuardEvent(int Post, Walk? Walk);

/// <summary>
/// A switch was thrown, or fell back.
/// </summary>
public sealed record SwitchedEvent(string Name, bool On, long? Until, long At);

/// <summary>
/// A guard on the radio.
/// </summary>
public sealed record RadioEvent(string Text, long At);

/// <summary>
/// The two got one step further.
/// </summary>
/// <param name="Step">One of <see cref="Steps"/>.</param>
/// <param name="At">When.</param>
public sealed record DoneEvent(string Step, long At);

/// <summary>
/// The heist is over.
/// </summary>
/// <param name="Won">True when they got out with the Lark.</param>
/// <param name="At">When.</param>
public sealed record OverEvent(bool Won, long At);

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

    /// <summary>
    /// The Lark is taken, the shutters are down and the police are on their way.
    /// </summary>
    public const string Escape = "escape";
    public const string Won = "won";
    public const string Lost = "lost";
}

/// <summary>
/// The names of the switches on the desk.
/// </summary>
public static class Switches
{
    public const string Loop = "loop";
    public const string Door = "door";
    public const string Lights = "lights";
    public const string Hall = "hall";
}

/// <summary>
/// What the two have to do, in order.
/// </summary>
public static class Steps
{
    /// <summary>The key card is found.</summary>
    public const string Card = "card";

    /// <summary>The gallery's door is open.</summary>
    public const string Door = "door";

    /// <summary>The fake painting is found, and the symbols behind it.</summary>
    public const string Fake = "fake";

    /// <summary>The vault is open.</summary>
    public const string Vault = "vault";

    /// <summary>The Lark is taken.</summary>
    public const string Lark = "lark";
}

/// <summary>
/// The names of what the agent can walk up to.
/// </summary>
public static class Things
{
    /// <summary>The memo on the cloakroom's counter.</summary>
    public const string Memo = "memo";

    /// <summary>The coats are "coat-0" to "coat-7".</summary>
    public const string Coat = "coat-";

    /// <summary>The gallery's door, from the hall.</summary>
    public const string Door = "door";

    /// <summary>The paintings are "picture-0" to "picture-3".</summary>
    public const string Picture = "picture-";

    /// <summary>The vault's lock.</summary>
    public const string Lock = "lock";

    /// <summary>The pedestal in the vault.</summary>
    public const string Lark = "lark";

    /// <summary>The shutters on the way out are "shutter-0" to "shutter-3".</summary>
    public const string Shutter = "shutter-";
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
    public const string Coat = "coat";
    public const string Picture = "picture";
}
