using System.Text.Json;
using System.Text.Json.Serialization;
using GrainWire.Contracts.Generators;
using GrainWire.Tests.Support;

namespace GrainWire.Tests.Contracts;

/// <summary>
/// The TypeScript the contract generator writes in a project that sets <c>GrainWireTypeScriptFile</c>.
/// </summary>
public sealed class RoomContractTypeScriptTests
{
    private static string Normalized(string text) => text.ReplaceLineEndings("\n").TrimEnd('\n');

    [Fact]
    public async Task The_types_the_typescript_tests_use_are_what_the_generator_writes_from_the_test_rooms_contract()
    {
        // The source of the test rooms' contract, and the file the build of tests/GrainWire.TestHost wrote from it:
        // the TypeScript tests compile against that file. This test fails when the two have drifted apart.
        string source = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "contracts", "ContractRooms.cs"));
        string written = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "contracts", "contracts.ts"));

        Compiled compiled = await ContractCompiler.RunAsync(source, typeScriptFile: "contracts.ts", assemblyName: "GrainWire.TestHost");

        Assert.Empty(compiled.Messages);
        compiled.AssertCompiles();
        Assert.True(Normalized(written) == Normalized(compiled.TypeScript),
            "clients/ts/test/generated/contracts.ts is not what the generator writes. Build tests/GrainWire.TestHost and commit the file.\n\n"
            + compiled.TypeScript);
    }

    [Fact]
    public async Task What_the_contract_says_is_what_the_serializer_writes()
    {
        // The generator works from the types alone. Here the real serializer writes real values, and each must have
        // the members, and only the members, the generated TypeScript declares.
        string typeScript = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "contracts", "contracts.ts"));
        JsonRoomSerializer serializer = new();
        PlayerScore score = new("alice", 30, Medal.Gold);
        (string Name, object Value)[] values =
        [
            ("AddPointsRequest", new AddPointsRequest(3, "note")),
            ("PlayerScore", score),
            ("ScoreChange", new ScoreChange(score, 3, null, DateTimeOffset.UnixEpoch)),
            ("CheerRequest", new CheerRequest(Mood.Wild, 2)),
            ("Cheered", new Cheered { Player = "bob", Mood = Mood.Happy, Times = 1, Internal = "x" }),
            ("ScoreboardView", new ScoreboardView(new Dictionary<string, int> { ["alice"] = 30 }, [score], null, "bob")),
        ];

        foreach ((string name, object value) in values)
        {
            using JsonDocument json = JsonDocument.Parse(serializer.Serialize(value)!);
            string declaration = typeScript[typeScript.IndexOf($"export interface {name} {{", StringComparison.Ordinal)..];
            declaration = declaration[..declaration.IndexOf("\n}", StringComparison.Ordinal)];
            string[] declared =
            [
                .. declaration.Split('\n').Skip(1).Select(line => line.Trim())
                    .Where(line => !line.StartsWith("/**", StringComparison.Ordinal))
                    .Select(line => line[..line.IndexOf(':')].TrimEnd('?')),
            ];
            Assert.Equal(json.RootElement.EnumerateObject().Select(member => member.Name), declared);
        }

        // An enum by number, an enum by name, and a renamed member.
        Assert.Equal("""{"player":"alice","points":30,"medal":3}""", System.Text.Encoding.UTF8.GetString(serializer.Serialize(score)!));
        Assert.Contains("\"mood\":\"Wild\"", System.Text.Encoding.UTF8.GetString(serializer.Serialize(values[3].Value)!));
        Assert.Contains("\"from\":\"bob\"", System.Text.Encoding.UTF8.GetString(serializer.Serialize(values[4].Value)!));
    }

    [Theory]
    [InlineData("WhiteMs")]
    [InlineData("URLValue")]
    [InlineData("ID")]
    [InlineData("IPAddress")]
    [InlineData("iPhone")]
    [InlineData("X")]
    [InlineData("Xy")]
    [InlineData("XYZ")]
    [InlineData("A1B2")]
    [InlineData("_under")]
    [InlineData("Čas")]
    [InlineData("I Am")]
    [InlineData("AB C")]
    public void A_member_gets_the_name_the_serializers_camel_case_gives_it(string name) =>
        Assert.Equal(JsonNamingPolicy.CamelCase.ConvertName(name), TypeScriptTypes.CamelCase(name));

    [Fact]
    public async Task Each_kind_of_net_type_is_written_as_the_serializer_writes_it()
    {
        Compiled compiled = await ContractCompiler.RunAsync("""
            using System.Collections.Immutable;
            using System.Text.Json;
            using System.Text.Json.Nodes;
            using System.Text.Json.Serialization;

            namespace Shapes;

            public enum Plain { A, B = 5 }

            [Flags] public enum Bits { None = 0, One = 1, Two = 2 }

            public enum Empty;

            [JsonConverter(typeof(JsonStringEnumConverter))]
            public enum Named { First, [JsonStringEnumMemberName("2nd")] Second }

            [JsonConverter(typeof(CustomConverter))]
            public sealed class Custom;

            public sealed class CustomConverter : JsonConverter<Custom>
            {
                public override Custom Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => new();
                public override void Write(Utf8JsonWriter writer, Custom value, JsonSerializerOptions options) => writer.WriteNullValue();
            }

            public class Parent
            {
                /// <summary>The <see cref="Parent"/>'s id, see <c>docs</c> and <paramref name="x"/> */ end.</summary>
                public int Id { get; set; }
                public virtual string Kind => "parent";
                public string? Hidden { get; set; }
            }

            public sealed class Child : Parent
            {
                public override string Kind => "child";
                public new int Hidden { get; set; }
                public Child? Next { get; set; }
            }

            public interface IShape { double Area { get; } }

            public struct Point { public int X { get; set; } public int Y; [JsonInclude] public int Z; }

            public sealed record Page<T>(List<T> Items, int Total, T? First);

            public sealed class Everything
            {
                public bool Flag { get; set; }
                public char Letter { get; set; }
                public byte Small { get; set; }
                public long Big { get; set; }
                public ulong Bigger { get; set; }
                public float Single { get; set; }
                public double Double { get; set; }
                public decimal Money { get; set; }
                public int? MaybeNumber { get; set; }
                public string Text { get; set; } = "";
                public string? MaybeText { get; set; }
                public DateTime When { get; set; }
                public DateTimeOffset At { get; set; }
                public DateOnly Day { get; set; }
                public TimeOnly Time { get; set; }
                public TimeSpan Span { get; set; }
                public Guid Id { get; set; }
                public Uri? Link { get; set; }
                public Version? Version { get; set; }
                public byte[] Bytes { get; set; } = [];
                public ReadOnlyMemory<byte> MoreBytes { get; set; }
                public int[] Numbers { get; set; } = [];
                public string?[] MaybeTexts { get; set; } = [];
                public List<Point> Points { get; set; } = [];
                public IReadOnlyList<Guid?> Ids { get; set; } = [];
                public IEnumerable<IShape> Shapes { get; set; } = [];
                public ImmutableArray<int> Fixed { get; set; }
                public HashSet<string> Set { get; set; } = [];
                public Dictionary<string, int> ByName { get; set; } = [];
                public IReadOnlyDictionary<int, Child?> ById { get; set; } = new Dictionary<int, Child?>();
                public System.Collections.IList Loose { get; set; } = new List<object>();
                public KeyValuePair<string, int> Pair { get; set; }
                public (int, string) Tuple { get; set; }
                public object? Anything { get; set; }
                public JsonElement Raw { get; set; }
                public JsonNode? Node { get; set; }
                public Custom Custom { get; set; } = new();
                public Plain Plain { get; set; }
                public Plain? MaybePlain { get; set; }
                public Bits Bits { get; set; }
                public Empty Empty { get; set; }
                public Named Named { get; set; }
                [JsonConverter(typeof(JsonStringEnumConverter<Plain>))] public Plain PlainByName { get; set; }
                [JsonConverter(typeof(JsonStringEnumConverter<Plain>))] public Plain? MaybePlainByName { get; set; }
                [JsonConverter(typeof(CustomConverter))] public Child? Converted { get; set; }
                public Page<Child> Children { get; set; } = new([], 0, null);
                public Page<int> Counts { get; set; } = new([], 0, 0);
                [JsonPropertyName("re-named")] public int Renamed { get; set; }
                [JsonPropertyName("$id")] public int Dollar { get; set; }
                [JsonIgnore] public int Ignored { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.Never)] public int Kept { get; set; }
                [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public int Sometimes { get; set; }
                [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
                public int WriteOnly { set { } }
                public int this[int index] => index;
                public static int Shared { get; set; }
                internal int Internal { get; set; }
                public int PrivateGetter { private get; set; }
                [JsonInclude] public int Included { private get; set; }
                public int Field;
                public URLHolder URLValue { get; set; } = new();
            }

            public sealed class URLHolder { public int ID { get; set; } }

            /// <summary>A room of every shape.</summary>
            [RoomContract("shapes", View = typeof(int?))]
            public interface IShapesRoom
            {
                [RoomCommand("all")] Task<Everything> All(Everything everything);
                [RoomCommand("list")] Task<List<Child>?> List(string? filter);
                [RoomCommand("count")] Task<int?> Count(int? limit);
                [RoomCommand("raw")] Task<JsonElement> Raw(object? anything);
                [RoomEvent("maybe")] void Maybe(Child? child);
                [RoomEvent("many")] void Many(Child[] children);
            }
            """, typeScriptFile: "shapes.ts", assemblyName: "Shapes.Contracts");

        Assert.Empty(compiled.Messages);
        compiled.AssertCompiles();
        Assert.Equal(""""
            // <auto-generated>
            //   Written by GrainWire from the room contracts of Shapes.Contracts. Do not edit: the next build writes it again.
            // </auto-generated>
            /* eslint-disable */

            import type { RoomDefinition } from "@grainwire/client";

            export const Bits = { None: 0, One: 1, Two: 2 } as const;
            export type Bits = number;

            export interface Child {
              /** The Parent's id, see docs and x *\/ end. */
              id: number;
              kind: string;
              hidden: number;
              next?: Child | null;
            }

            export const Empty = {} as const;
            export type Empty = number;

            export interface Everything {
              flag: boolean;
              letter: string;
              small: number;
              big: number;
              bigger: number;
              single: number;
              double: number;
              money: number;
              maybeNumber?: number | null;
              text: string;
              maybeText?: string | null;
              when: string;
              at: string;
              day: string;
              time: string;
              span: string;
              id: string;
              link?: string | null;
              version?: string | null;
              bytes: string;
              moreBytes: string;
              numbers: number[];
              maybeTexts: (string | null)[];
              points: Point[];
              ids: (string | null)[];
              shapes: IShape[];
              fixed: number[];
              set: string[];
              byName: { [key: string]: number };
              byId: { [key: string]: Child | null };
              loose: unknown[];
              pair: { key: string; value: number };
              tuple: unknown;
              anything?: unknown;
              raw: unknown;
              node?: unknown;
              custom: unknown;
              plain: Plain;
              maybePlain?: Plain | null;
              bits: Bits;
              empty: Empty;
              named: Named;
              plainByName: "A" | "B";
              maybePlainByName?: "A" | "B" | null;
              converted?: unknown;
              children: Page<Child>;
              counts: Page<number>;
              "re-named": number;
              $id: number;
              kept: number;
              sometimes?: number;
              included: number;
              urlValue: URLHolder;
            }

            export interface IShape {
              area: number;
            }

            export type Named = "First" | "2nd";

            export interface Page<T> {
              items: T[];
              total: number;
              first?: T | null;
            }

            export const Plain = { A: 0, B: 5 } as const;
            export type Plain = (typeof Plain)[keyof typeof Plain];

            export interface Point {
              x: number;
              z: number;
            }

            export interface URLHolder {
              id: number;
            }

            /** A room of every shape. */
            export interface ShapesRoom {
              view: number | undefined;
              commands: {
                "all": { data: Everything; result: Everything };
                "list": { data: string | null; result: Child[] | undefined };
                "count": { data: number | null; result: number | undefined };
                "raw": { data: unknown; result: unknown };
              };
              events: {
                "maybe": Child | undefined;
                "many": Child[];
              };
            }

            /** The room type "shapes" with its contract: pass it to `client.join`. */
            export const ShapesRoom: RoomDefinition<ShapesRoom> = { type: "shapes" };
            """", compiled.TypeScript);
    }

    [Fact]
    public async Task A_member_the_serializer_insists_on_reading_is_not_optional_though_it_may_be_null()
    {
        const string Source = """
            using System.Text.Json.Serialization;

            public sealed class Note
            {
                public required string? Text { get; init; }
                [JsonRequired] public int? Stars { get; set; }
                public required string Author { get; init; }
                [JsonInclude, JsonRequired] public string? Tag;
                public string? Mood { get; set; }
            }

            [RoomContract("notes")]
            public interface INoteRoom { [RoomCommand("add")] Task Add(Note note); }
            """;

        Compiled compiled = await ContractCompiler.RunAsync(Source, typeScriptFile: "notes.ts");

        Assert.Empty(compiled.Messages);
        compiled.AssertCompiles();
        Assert.Contains(
            "export interface Note {\n  text: string | null;\n  stars: number | null;\n  author: string;\n  tag: string | null;\n  mood?: string | null;\n}",
            compiled.TypeScript);

        // What the types now refuse is what the serializer refuses: a payload without the key. With the key and
        // null it reads. RequiredNote is the class above, compiled into this test.
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RequiredNote>("""{"stars":1,"author":"ann","tag":null}""", JsonSerializerOptions.Web));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RequiredNote>("""{"text":"a","author":"ann","tag":null}""", JsonSerializerOptions.Web));
        Assert.Null(JsonSerializer.Deserialize<RequiredNote>("""{"text":null,"stars":null,"author":"ann","tag":null}""", JsonSerializerOptions.Web)!.Text);
    }

    private sealed class RequiredNote
    {
        public required string? Text { get; init; }

        [JsonRequired]
        public int? Stars { get; set; }

        public required string Author { get; init; }

        // Assigned by the serializer alone.
        [JsonInclude]
        [JsonRequired]
        public string? Tag = null;

        public string? Mood { get; set; }
    }

    [Fact]
    public async Task The_contracts_of_a_project_share_one_file_and_each_type_is_declared_once()
    {
        Compiled compiled = await ContractCompiler.RunAsync("""
            namespace Shared
            {
                public sealed record Chat(string Text);

                [RoomContract("b-room")]
                public interface IBRoom { [RoomEvent("said")] void Said(Chat chat); }

                [RoomContract("a-room")]
                public interface AContract { [RoomCommand("say")] void Say(Chat chat); }
            }
            """, typeScriptFile: "x.ts");

        Assert.Empty(compiled.Messages);
        string typeScript = compiled.TypeScript;
        Assert.Single(typeScript.Split("export interface Chat {"), part => part.Contains("@grainwire/client"));
        Assert.Equal(2, typeScript.Split("export interface Chat {").Length);

        // By name, whatever the order in the source. An interface whose name is not I and a capital keeps its name.
        Assert.True(typeScript.IndexOf("export interface AContract {", StringComparison.Ordinal)
                    < typeScript.IndexOf("export interface BRoom {", StringComparison.Ordinal));
        Assert.Contains("export const AContract: RoomDefinition<AContract> = { type: \"a-room\" };", typeScript);
        Assert.Contains("  commands: {};\n  events: {\n    \"said\": Chat;\n  };\n", typeScript);
        Assert.Contains("/** The contract of the room type \"b-room\". */", typeScript);
    }

    [Fact]
    public async Task Two_types_that_would_get_one_typescript_name_are_warned_about_and_the_first_is_written()
    {
        Compiled compiled = await ContractCompiler.RunAsync("""
            namespace One { public sealed record Item(int A); }
            namespace Two { public sealed record Item(string B); public sealed record Lobby(int C); }

            namespace Rooms
            {
                [RoomContract("lobby")]
                public interface ILobby
                {
                    [RoomEvent("one")] void One(One.Item item);
                    [RoomEvent("two")] void Two(Two.Item item);
                    [RoomEvent("three")] void Three(Two.Lobby lobby);
                }

                [RoomContract("hall")]
                public interface IHall;
            }

            namespace Other
            {
                [RoomContract("other-hall")]
                public interface IHall;
            }
            """, typeScriptFile: "x.ts");

        // Two contracts, two payload types, and a payload type and a contract.
        Assert.Equal(
        [
            "'Other.IHall' and 'Rooms.IHall' would both be written as the TypeScript type 'Hall': only the first is, so rename one",
            "'One.Item' and 'Two.Item' would both be written as the TypeScript type 'Item': only the first is, so rename one",
            "'Two.Lobby' and 'Rooms.ILobby' would both be written as the TypeScript type 'Lobby': only the first is, so rename one",
        ], compiled.Messages);
        Assert.All(compiled.Reported, diagnostic =>
        {
            Assert.Equal("GW0019", diagnostic.Id);
            Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Warning, diagnostic.Severity);
        });

        string typeScript = compiled.TypeScript;
        Assert.Contains("export const Hall: RoomDefinition<Hall> = { type: \"other-hall\" };", typeScript);
        Assert.DoesNotContain("\"hall\"", typeScript);
        Assert.Contains("export interface Item {\n  a: number;\n}", typeScript);
        Assert.DoesNotContain("b: string", typeScript);
        Assert.Contains("export interface Lobby {\n  c: number;\n}", typeScript);
        Assert.DoesNotContain("RoomDefinition<Lobby>", typeScript);
    }

    [Fact]
    public async Task No_typescript_is_written_in_a_project_that_does_not_ask_for_it()
    {
        const string Source = """
            [RoomContract("quiet")]
            public interface IQuietRoom { [RoomCommand("hush")] void Hush(); }
            """;

        Assert.Empty((await ContractCompiler.RunAsync(Source)).Sources);
        Assert.Empty((await ContractCompiler.RunAsync(Source, typeScriptFile: " ")).Sources);
        Assert.Equal([ContractCompiler.TypeScriptSource], (await ContractCompiler.RunAsync(Source, typeScriptFile: "quiet.ts")).Sources.Keys);
    }

    [Fact]
    public async Task A_project_that_asks_for_the_file_and_declares_no_contract_says_so_in_place_of_the_typescript()
    {
        // The build target copies only lines behind the marker. Were nothing written here, the file an earlier
        // build left on disk would stay, and the target would go on copying contracts that are gone.
        Compiled compiled = await ContractCompiler.RunAsync("public interface INothing;", typeScriptFile: "none.ts");

        string carrier = Assert.Single(compiled.Sources).Value;
        Assert.Equal(TypeScriptWriter.NoContracts, carrier);
        Assert.DoesNotContain(TypeScriptWriter.LineMarker, carrier);
        compiled.AssertCompiles();
    }
}
