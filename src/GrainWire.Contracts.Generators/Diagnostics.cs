using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// What the analyzer reports. The ids are listed in <c>docs/contracts.md</c>.
/// </summary>
internal static class Diagnostics
{
    private const string Category = "GrainWire.Contracts";

    public static readonly DiagnosticDescriptor InvalidRoomType = Error("GW0001",
        "A room contract names a room type",
        "'{0}' is not a room type name: use 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' and '-'");

    public static readonly DiagnosticDescriptor InvalidName = Error("GW0002",
        "A command or an event of a room contract has a name the wire can carry",
        "'{0}' is not {1} name: use 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' and '-'");

    public static readonly DiagnosticDescriptor NotCommandOrEvent = Error("GW0003",
        "Every member of a room contract is a command or an event",
        "'{0}' is a member of the room contract '{1}', so it must be a method with either [RoomCommand] or [RoomEvent]");

    public static readonly DiagnosticDescriptor CommandSignature = Error("GW0004",
        "A command of a room contract has a signature a client can send",
        "The command '{0}' must not be generic, takes no parameter or one by value, and returns Task, Task<T> or void");

    public static readonly DiagnosticDescriptor EventSignature = Error("GW0005",
        "An event of a room contract has a signature a room can send",
        "The event '{0}' must not be generic, takes no parameter or one by value, and returns void");

    public static readonly DiagnosticDescriptor DuplicateName = Error("GW0006",
        "A room contract declares each command and each event once",
        "The room contract '{0}' declares the {1} '{2}' more than once");

    public static readonly DiagnosticDescriptor MemberNameTaken = Error("GW0007",
        "The members of a room contract give its room proxy members with different names",
        "'{0}' would give the room proxy a second member named '{1}': rename the method");

    public static readonly DiagnosticDescriptor GenericContract = Error("GW0008",
        "A room contract is not generic",
        "The room contract '{0}' must not be generic");

    public static readonly DiagnosticDescriptor NotAContract = Error("GW0009",
        "The type named is a room contract",
        "'{0}' is not a room contract: name an interface that has [RoomContract]");

    public static readonly DiagnosticDescriptor NotAProxyClass = Error("GW0010",
        "A room proxy is a partial class",
        "'{0}' has [RoomProxy], so it must be a partial class that is neither static nor a record");

    public static readonly DiagnosticDescriptor NotARoom = Error("GW0011",
        "Only a room implements a room contract",
        "'{0}' has [ImplementsContract], so it must be a partial class that derives from RoomGrain<TState>");

    public static readonly DiagnosticDescriptor RoomTypeMismatch = Error("GW0012",
        "A room has the room type of its contract",
        "'{0}' is the room type '{1}', but its contract '{2}' is for the room type '{3}'");

    public static readonly DiagnosticDescriptor MissingHandler = Error("GW0013",
        "A room handles every command of its contract",
        "'{0}' has no [OnMessage(\"{1}\")] handler that members may send, but its contract '{2}' declares that command");

    public static readonly DiagnosticDescriptor HandlerPayloadMismatch = Error("GW0014",
        "A handler takes the payload its contract declares",
        "The handler of '{0}' {1}, but the contract '{2}' declares {3}");

    public static readonly DiagnosticDescriptor HandlerResultMismatch = Error("GW0015",
        "A handler returns the result its contract declares",
        "The handler of '{0}' {1}, but the contract '{2}' declares the result '{3}'");

    public static readonly DiagnosticDescriptor HandlerNotInContract = Warning("GW0016",
        "A room contract declares every command members may send",
        "Members may send '{0}', but the contract '{1}' does not declare it: declare it there, or allow it from server code only");

    public static readonly DiagnosticDescriptor EventNotInContract = Warning("GW0017",
        "A room contract declares every event the room sends",
        "The contract '{1}' declares no event '{0}'");

    public static readonly DiagnosticDescriptor EventDataMismatch = Warning("GW0018",
        "An event carries the data its contract declares",
        "The event '{0}' is sent {1}, but the contract '{2}' declares {3}");

    public static readonly DiagnosticDescriptor TypeScriptNameTaken = Warning("GW0019",
        "The types written as TypeScript have different names",
        "'{0}' and '{1}' would both be written as the TypeScript type '{2}': only the first is, so rename one");

    public static readonly ImmutableArray<DiagnosticDescriptor> ForAnalyzer =
    [
        InvalidRoomType, InvalidName, NotCommandOrEvent, CommandSignature, EventSignature, DuplicateName, MemberNameTaken,
        GenericContract, NotAContract, NotAProxyClass, NotARoom, RoomTypeMismatch, MissingHandler, HandlerPayloadMismatch,
        HandlerResultMismatch, HandlerNotInContract, EventNotInContract, EventDataMismatch,
    ];

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static DiagnosticDescriptor Warning(string id, string title, string message) =>
        new(id, title, message, Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);
}
