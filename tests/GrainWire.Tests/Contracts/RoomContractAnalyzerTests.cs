namespace GrainWire.Tests.Contracts;

/// <summary>
/// What the contract analyzer reports: a contract that is not well formed, a room that does not do what its contract
/// declares, and the two attributes on something they cannot be on.
/// </summary>
public sealed class RoomContractAnalyzerTests
{
    private const string Contract = """
        public sealed record MoveRequest(string From, string To);
        public sealed record MoveResult(int Number);
        public sealed record MovedEvent(string From, string To);
        public class GameState;

        [RoomContract("chess")]
        public interface IChessRoom
        {
            [RoomCommand("move")] Task<MoveResult> Move(MoveRequest request);
            [RoomCommand("resign")] Task Resign();
            [RoomEvent("moved")] void Moved(MovedEvent data);
            [RoomEvent("finished")] void Finished();
            [RoomEvent("noted")] void Noted(string? note);
        }

        """;

    [Fact]
    public async Task A_contract_that_is_well_formed_and_a_room_that_follows_it_report_nothing()
    {
        Compiled compiled = await ContractCompiler.RunAsync(Contract + """
            public interface IShared
            {
                const string Version = "1";
                static int Count => 1;
                [RoomCommand("ping")] void Ping();
            }

            [RoomContract("lobby", View = typeof(GameState))]
            public interface ILobbyRoom : IShared
            {
                [RoomCommand("typing")] void Typing();
                [RoomEvent("typing")] void SomeoneTyping(string player);
            }

            public abstract class Base : RoomGrain<GameState>
            {
                [OnMessage("resign")]
                public virtual void Resign(PlayerId player) => Broadcast("finished");
            }

            [RoomType("chess")]
            [ImplementsContract(typeof(IChessRoom))]
            public partial class ChessGame : Base
            {
                // A value task, a result of the declared type, and a payload after the sender.
                [OnMessage("move")]
                public ValueTask<MoveResult> Move(PlayerId player, MoveRequest request)
                {
                    Broadcast("moved", new MovedEvent(request.From, request.To), except: player);
                    SendTo(player, "noted", null);
                    SendTo(player, "noted", "text", keep: true);
                    Broadcast(player.Value, 1); // A name that is computed is not checked.
                    return new ValueTask<MoveResult>(new MoveResult(1));
                }

                // The handler of the base class is the room's, and so is an override of it.
                public override void Resign(PlayerId player) => Broadcast("finished", null);

                // Not for members, so not the contract's business.
                [OnMessage("admin-close", From = CommandSenders.Server)]
                public void AdminClose() => CloseRoom();
            }
            """);

        Assert.Empty(compiled.Messages);
        compiled.AssertCompiles();
    }

    [Fact]
    public async Task A_contract_that_is_not_well_formed_is_an_error_at_each_member()
    {
        Compiled compiled = await ContractCompiler.RunAsync("""
            [RoomContract("chess/1")]
            public interface IBadRoom<T>
            {
                [RoomCommand("mo ve")] Task Spaced();
                [RoomEvent("")] void Empty();
                int Property { get; }
                void Neither();
                [RoomCommand("both")] [RoomEvent("both")] void Both();
                [RoomCommand("two")] Task Two(int a, int b);
                [RoomCommand("by-ref")] Task ByRef(ref int a);
                [RoomCommand("number")] int Number();
                [RoomCommand("value-task")] ValueTask Later();
                [RoomCommand("generic")] Task Generic<TData>(TData data);
                [RoomEvent("answered")] Task Answered();
                [RoomEvent("wide")] void Wide(int a, int b);
                [RoomCommand("same")] Task First();
                [RoomCommand("same")] Task Second();
                [RoomEvent("seen")] void Seen();
                [RoomEvent("seen")] void SeenAgain();
                [RoomCommand("x")] Task Overloaded();
                [RoomCommand("y")] Task Overloaded(int a);
                [RoomEvent("left")] void Left();
                [RoomCommand("on-left")] Task OnLeft();
                [RoomCommand("room")] Task Room();
            }
            """);

        Assert.Equal(
        [
            "'chess/1' is not a room type name: use 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' and '-'",
            "The room contract 'IBadRoom<T>' must not be generic",
            "'mo ve' is not a command name: use 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' and '-'",
            "'' is not an event name: use 1 to 128 characters of A-Z, a-z, 0-9, '_', '.', '~' and '-'",
            "'Property' is a member of the room contract 'IBadRoom<T>', so it must be a method with either [RoomCommand] or [RoomEvent]",
            "'Neither' is a member of the room contract 'IBadRoom<T>', so it must be a method with either [RoomCommand] or [RoomEvent]",
            "'Both' is a member of the room contract 'IBadRoom<T>', so it must be a method with either [RoomCommand] or [RoomEvent]",
            "The command 'two' must not be generic, takes no parameter or one by value, and returns Task, Task<T> or void",
            "The command 'by-ref' must not be generic, takes no parameter or one by value, and returns Task, Task<T> or void",
            "The command 'number' must not be generic, takes no parameter or one by value, and returns Task, Task<T> or void",
            "The command 'value-task' must not be generic, takes no parameter or one by value, and returns Task, Task<T> or void",
            "The command 'generic' must not be generic, takes no parameter or one by value, and returns Task, Task<T> or void",
            "The event 'answered' must not be generic, takes no parameter or one by value, and returns void",
            "The event 'wide' must not be generic, takes no parameter or one by value, and returns void",
            "The room contract 'IBadRoom<T>' declares the command 'same' more than once",
            "The room contract 'IBadRoom<T>' declares the event 'seen' more than once",
            "'Overloaded' would give the room proxy a second member named 'Overloaded': rename the method",
            "'OnLeft' would give the room proxy a second member named 'OnLeft': rename the method",
            "'Room' would give the room proxy a second member named 'Room': rename the method",
        ], compiled.Messages);
        Assert.Equal(
        [
            "GW0001", "GW0008", "GW0002", "GW0002", "GW0003", "GW0003", "GW0003", "GW0004", "GW0004", "GW0004", "GW0004", "GW0004",
            "GW0005", "GW0005", "GW0006", "GW0006", "GW0007", "GW0007", "GW0007",
        ], compiled.Ids);
        Assert.All(compiled.Reported, diagnostic => Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Error, diagnostic.Severity));
    }

    [Fact]
    public async Task The_attributes_on_what_they_cannot_be_on_are_errors()
    {
        Compiled compiled = await ContractCompiler.RunAsync(Contract + """
            public interface IPlain;

            [RoomProxy(typeof(IPlain))]
            public partial class OfNoContract;

            [RoomProxy(typeof(IChessRoom))]
            public partial record OfARecord;

            [ImplementsContract(typeof(IChessRoom))]
            public partial class NoRoom;

            [RoomType("plain")]
            [ImplementsContract(typeof(string))]
            public partial class RoomOfNoContract : RoomGrain<GameState>;
            """);

        Assert.Equal(
        [
            "'IPlain' is not a room contract: name an interface that has [RoomContract]",
            "'OfARecord' has [RoomProxy], so it must be a partial class that is neither static nor a record",
            "'NoRoom' has [ImplementsContract], so it must be a partial class that derives from RoomGrain<TState>",
            "'string' is not a room contract: name an interface that has [RoomContract]",
        ], compiled.Messages);
    }

    [Fact]
    public async Task A_room_that_does_not_handle_its_contracts_commands_as_declared_is_an_error()
    {
        Compiled compiled = await ContractCompiler.RunAsync(Contract + """
            [RoomContract("draughts")]
            public interface IDraughtsRoom
            {
                [RoomCommand("move")] Task<MoveResult> Move(MoveRequest request);
                [RoomCommand("resign")] Task Resign();
                [RoomCommand("offer")] Task Offer(string note);
                [RoomCommand("count")] Task<int> Count();
                [RoomCommand("close")] Task Close();
                [RoomCommand("missing")] Task Missing();
            }

            [RoomType("chess")]
            [ImplementsContract(typeof(IDraughtsRoom))]
            public partial class Game : RoomGrain<GameState>
            {
                [OnMessage("move")] public string Move(PlayerId player, MovedEvent request) => "";
                [OnMessage("resign")] public void Resign(int reason) { }
                [OnMessage("offer")] public void Offer(PlayerId player) { }
                [OnMessage("count")] public Task Count() => Task.CompletedTask;
                [OnMessage("close", From = CommandSenders.Server)] public void Close() { }
            }
            """);

        Assert.Equal(
        [
            "'Game' is the room type 'chess', but its contract 'IDraughtsRoom' is for the room type 'draughts'",
            "'Game' has no [OnMessage(\"missing\")] handler that members may send, but its contract 'IDraughtsRoom' declares that command",
            "The handler of 'move' takes a payload of type 'MovedEvent', but the contract 'IDraughtsRoom' declares a payload of type 'MoveRequest'",
            "The handler of 'move' returns 'string', but the contract 'IDraughtsRoom' declares the result 'MoveResult'",
            "The handler of 'resign' takes a payload of type 'int', but the contract 'IDraughtsRoom' declares no payload",
            "The handler of 'offer' takes no payload, but the contract 'IDraughtsRoom' declares a payload of type 'string'",
            "The handler of 'count' returns no result, but the contract 'IDraughtsRoom' declares the result 'int'",
            "'Game' has no [OnMessage(\"close\")] handler that members may send, but its contract 'IDraughtsRoom' declares that command",
        ], compiled.Messages);
        Assert.Equal(["GW0012", "GW0013", "GW0014", "GW0015", "GW0014", "GW0014", "GW0015", "GW0013"], compiled.Ids);
        Assert.All(compiled.Reported, diagnostic => Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Error, diagnostic.Severity));
    }

    [Fact]
    public async Task A_type_the_compiler_takes_for_another_does_not_fit_when_the_two_differ_in_json()
    {
        // A byte[] is an IReadOnlyList<byte> to the compiler. The serializer writes the one as a Base64 string and
        // reads the other from an array of numbers, so the room or the client that reads it fails.
        Compiled compiled = await ContractCompiler.RunAsync("""
            public class GameState;

            [RoomContract("files")]
            public interface IFileRoom
            {
                [RoomCommand("upload")] Task Upload(byte[] content);
                [RoomCommand("download")] Task<IReadOnlyList<byte>> Download();
                [RoomCommand("sizes")] Task<IReadOnlyList<long>> Sizes();
                [RoomCommand("parts")] Task<IEnumerable<IReadOnlyList<byte>>> Parts();
                [RoomEvent("uploaded")] void Uploaded(IReadOnlyList<byte> content);
                [RoomEvent("counted")] void Counted(IReadOnlyCollection<int> sizes);
            }

            [RoomType("files")]
            [ImplementsContract(typeof(IFileRoom))]
            public sealed partial class FileRoom : RoomGrain<GameState>
            {
                [OnMessage("upload")]
                public void Upload(IReadOnlyList<byte> content)
                {
                    byte[] bytes = [.. content];
                    Broadcast("uploaded", bytes);
                    BroadcastUploaded(bytes);
                    SendUploadedTo(new PlayerId("ann"), bytes);

                    // The same in JSON: these fit.
                    Broadcast("uploaded", content);
                    BroadcastUploaded(new List<byte>(bytes));
                    Broadcast("counted", new List<int> { 1 });
                    BroadcastCounted(new[] { 1 });
                }

                [OnMessage("download")] public byte[] Download() => [];
                [OnMessage("sizes")] public List<long> Sizes() => [];
                [OnMessage("parts")] public Task<List<byte[]>> Parts() => Task.FromResult<List<byte[]>>([]);
            }
            """);

        Assert.Equal(
        [
            "The handler of 'upload' takes a payload of type 'IReadOnlyList<byte>', but the contract 'IFileRoom' declares a payload of type 'byte[]'",
            "The event 'uploaded' is sent with data of type 'byte[]', but the contract 'IFileRoom' declares data of type 'IReadOnlyList<byte>'",
            "The event 'uploaded' is sent with data of type 'byte[]', but the contract 'IFileRoom' declares data of type 'IReadOnlyList<byte>'",
            "The event 'uploaded' is sent with data of type 'byte[]', but the contract 'IFileRoom' declares data of type 'IReadOnlyList<byte>'",
            "The handler of 'download' returns 'byte[]', but the contract 'IFileRoom' declares the result 'IReadOnlyList<byte>'",
            "The handler of 'parts' returns 'List<byte[]>', but the contract 'IFileRoom' declares the result 'IEnumerable<IReadOnlyList<byte>>'",
        ], compiled.Messages);
        Assert.Equal(["GW0014", "GW0018", "GW0018", "GW0018", "GW0015", "GW0015"], compiled.Ids);
        compiled.AssertCompiles();
    }

    [Fact]
    public async Task A_value_that_may_be_null_does_not_fit_where_the_contract_declares_one_that_is_not()
    {
        // The generated TypeScript promises `string` for Get; a null result reaches the browser as undefined.
        Compiled compiled = await ContractCompiler.RunAsync("""
            public class GameState;

            [RoomContract("notes")]
            public interface INoteRoom
            {
                [RoomCommand("get")] Task<string> Get();
                [RoomCommand("get-later")] Task<string> GetLater();
                [RoomCommand("count")] Task<int> Count();
                [RoomCommand("find")] Task<string?> Find();
                [RoomCommand("find-later")] Task<string?> FindLater();
                [RoomCommand("set")] Task Set(string? note);
                [RoomCommand("add")] Task Add(string note);
                [RoomEvent("noted")] void Noted(string note);
                [RoomEvent("cleared")] void Cleared(string? note);
            }

            [RoomType("notes")]
            [ImplementsContract(typeof(INoteRoom))]
            public sealed partial class NoteRoom : RoomGrain<GameState>
            {
                private string? _note;

                [OnMessage("get")] public string? Get() => _note;
                [OnMessage("get-later")] public Task<string?> GetLater() => Task.FromResult(_note);
                [OnMessage("count")] public int Count() => 1;

                // The safe direction: a result that is never null where null is allowed.
                [OnMessage("find")] public string Find() => "";
                [OnMessage("find-later")] public ValueTask<string> FindLater() => new("");

                // A payload travels the other way: the contract lets a client send null, and this handler takes none.
                [OnMessage("set")] public void Set(string note) => _note = note;
                [OnMessage("add")]
                public void Add(string? note)
                {
                    Broadcast("noted", _note);
                    Broadcast("cleared", _note);
                    if (_note is not null)
                    {
                        // Known not to be null here, whatever the field is declared as.
                        Broadcast("noted", _note);
                    }

                    Broadcast("noted", _note!);
                    Broadcast("noted", null);
                }
            }
            """);

        Assert.Equal(
        [
            "The handler of 'get' returns 'string?', but the contract 'INoteRoom' declares the result 'string'",
            "The handler of 'get-later' returns 'string?', but the contract 'INoteRoom' declares the result 'string'",
            "The handler of 'set' takes a payload of type 'string', but the contract 'INoteRoom' declares a payload of type 'string?'",
            "The event 'noted' is sent with data of type 'string?', but the contract 'INoteRoom' declares data of type 'string'",
            "The event 'noted' is sent without data, but the contract 'INoteRoom' declares data of type 'string'",
        ], compiled.Messages);
        Assert.Equal(["GW0015", "GW0015", "GW0014", "GW0018", "GW0018"], compiled.Ids);
    }

    [Fact]
    public async Task Only_a_method_the_room_finds_when_it_runs_counts_as_a_handler()
    {
        // The room looks for handlers among its instance methods and those it inherits: a static method and a
        // private one of a base class are not among them, so the silo would not start.
        Compiled compiled = await ContractCompiler.RunAsync("""
            public class GameState;

            [RoomContract("cards")]
            public interface ICardRoom
            {
                [RoomCommand("deal")] Task Deal();
                [RoomCommand("draw")] Task Draw();
                [RoomCommand("fold")] Task Fold();
                [RoomCommand("shuffle")] Task Shuffle();
            }

            public abstract class CardBase : RoomGrain<GameState>
            {
                [OnMessage("deal")] private void Deal() { }
                [OnMessage("shuffle")] protected void Shuffle() { }
            }

            [RoomType("cards")]
            [ImplementsContract(typeof(ICardRoom))]
            public sealed partial class CardRoom : CardBase
            {
                [OnMessage("draw")] public static void Draw() { }
                [OnMessage("fold")] private void Fold() { }
            }
            """);

        Assert.Equal(
        [
            "'CardRoom' has no [OnMessage(\"deal\")] handler that members may send, but its contract 'ICardRoom' declares that command",
            "'CardRoom' has no [OnMessage(\"draw\")] handler that members may send, but its contract 'ICardRoom' declares that command",
        ], compiled.Messages);
        Assert.Equal(["GW0013", "GW0013"], compiled.Ids);
    }

    [Fact]
    public async Task A_handler_only_server_code_may_send_is_not_made_good_by_OnCommand()
    {
        Compiled compiled = await ContractCompiler.RunAsync("""
            public class GameState;

            [RoomContract("log")]
            public interface ILogRoom
            {
                [RoomCommand("record")] Task Record();
                [RoomCommand("replay")] Task Replay();
            }

            [RoomType("log")]
            [ImplementsContract(typeof(ILogRoom))]
            public sealed partial class LogRoom : RoomGrain<GameState>
            {
                // A handler wins over OnCommand, so a member who sends "record" gets "forbidden".
                [OnMessage("record", From = CommandSenders.Server)] public void Record() { }

                // "replay" has no handler, and goes here.
                protected override Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) => Task.FromResult<object?>(null);
            }
            """);

        Assert.Equal(
            ["'LogRoom' has no [OnMessage(\"record\")] handler that members may send, but its contract 'ILogRoom' declares that command"],
            compiled.Messages);
    }

    [Fact]
    public async Task A_room_with_a_command_or_an_event_its_contract_does_not_declare_is_warned()
    {
        Compiled compiled = await ContractCompiler.RunAsync(Contract + """
            [RoomType("chess")]
            [ImplementsContract(typeof(IChessRoom))]
            public partial class ChessGame : RoomGrain<GameState>
            {
                private const string Typo = "movd";

                [OnMessage("move")]
                public MoveResult Move(PlayerId player, MoveRequest request)
                {
                    Broadcast(Typo, new MovedEvent(request.From, request.To));
                    Broadcast("moved", request);
                    Broadcast("moved", new { request.From, request.To });
                    Broadcast("moved");
                    SendTo(player, "finished", 1);
                    SendTo(player, name: "noted", data: 2);
                    return new MoveResult(1);
                }

                [OnMessage("resign")] public void Resign() { }

                [OnMessage("undo")] public void Undo() { }

                [OnMessage("hint", From = CommandSenders.Any)] public void Hint() { }
            }
            """);

        Assert.Equal(
        [
            "The contract 'IChessRoom' declares no event 'movd'",
            "The event 'moved' is sent with data of type 'MoveRequest', but the contract 'IChessRoom' declares data of type 'MovedEvent'",
            "The event 'moved' is sent with data of type '<anonymous type: string From, string To>', but the contract 'IChessRoom' declares data of type 'MovedEvent'",
            "The event 'moved' is sent without data, but the contract 'IChessRoom' declares data of type 'MovedEvent'",
            "The event 'finished' is sent with data of type 'int', but the contract 'IChessRoom' declares no data",
            "The event 'noted' is sent with data of type 'int', but the contract 'IChessRoom' declares data of type 'string?'",
            "Members may send 'undo', but the contract 'IChessRoom' does not declare it: declare it there, or allow it from server code only",
            "Members may send 'hint', but the contract 'IChessRoom' does not declare it: declare it there, or allow it from server code only",
        ], compiled.Messages);
        Assert.Equal(["GW0017", "GW0018", "GW0018", "GW0018", "GW0018", "GW0018", "GW0016", "GW0016"], compiled.Ids);
        Assert.All(compiled.Reported, diagnostic => Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Warning, diagnostic.Severity));
    }

    [Fact]
    public async Task A_room_that_takes_any_command_is_not_asked_for_a_handler_per_command()
    {
        Compiled compiled = await ContractCompiler.RunAsync(Contract + """
            [RoomType("chess")]
            [ImplementsContract(typeof(IChessRoom))]
            public partial class Bridge : RoomGrain<GameState>
            {
                protected override Task<object?> OnCommand(string name, PlayerId player, RoomPayload data) => Task.FromResult<object?>(null);
            }
            """);

        Assert.Empty(compiled.Messages);
    }

    [Fact]
    public async Task A_project_without_contracts_is_left_alone()
    {
        Compiled compiled = await ContractCompiler.RunAsync("""
            public class GameState;

            [RoomType("plain")]
            public class Plain : RoomGrain<GameState>
            {
                [OnMessage("move")]
                public void Move() => Broadcast("anything", 1);
            }
            """);

        Assert.Empty(compiled.Messages);
        Assert.Empty(compiled.Sources);
    }
}
