using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GrainWire.Client.Internal;
using GrainWire.Client.Protocol;

namespace GrainWire.Tests.Client;

/// <summary>
/// The .NET client's ordering engine against the ordering traces of docs/protocol-golden/ordering, which the tests of
/// every client run. docs/client-conformance.md says how to read them.
/// </summary>
public class OrderingTraceTests
{
    private const int TickMs = 10;
    private static readonly string s_directory = Path.Combine(AppContext.BaseDirectory, "golden", "ordering");

    [Theory]
    [InlineData("stream.json", 22)]
    [InlineData("history.json", 15)]
    [InlineData("handler-queue.json", 7)]
    [InlineData("random.json", 300)]
    public void C33_Every_trace_gives_the_app_what_it_says(string file, int count)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(s_directory, file)));
        JsonElement traces = document.RootElement.GetProperty("traces");
        Assert.Equal(count, traces.GetArrayLength());
        Assert.All(traces.EnumerateArray(), Run);
    }

    [Fact]
    public void A_trace_that_ends_when_something_arrives_is_checked_for_the_tick_of_that_moment()
    {
        // Event 1 is missing from 10 ms on, so the tick at 260 ms asks for it.
        const string Steps = """
            {"ms": 0, "snapshot": {"ri": "i1", "se": "e1", "at": 0}, "gives": ["snapshot i1/e1/0"]},
            {"ms": 10, "event": {"ri": "i1", "se": "e1", "seq": 2}},
            {"ms": 260, "event": {"ri": "i1", "se": "e1", "seq": 3}}
            """;
        using JsonDocument withoutTheTick = JsonDocument.Parse($$"""{"name": "short", "steps": [{{Steps}}]}""");
        using JsonDocument withTheTick = JsonDocument.Parse($$"""{"name": "whole", "steps": [{{Steps}}, {"ms": 260, "gives": ["sync"]}]}""");

        Exception exception = Assert.ThrowsAny<Exception>(() => Run(withoutTheTick.RootElement));
        Assert.Contains("short: the tick at 260 ms, after the last step, gave sync.", exception.Message);
        Run(withTheTick.RootElement);
    }

    [Fact]
    public void Every_file_of_traces_is_run()
    {
        string[] files = [.. Directory.GetFiles(s_directory).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
        Assert.Equal(["handler-queue.json", "history.json", "random.json", "stream.json"], files);
    }

    private static void Run(JsonElement trace)
    {
        string name = trace.GetProperty("name").GetString()!;
        OrderingEngine engine = new(Options(trace), 0);
        long ticked = 0;
        long now = 0;
        int index = 0;
        foreach (JsonElement step in trace.GetProperty("steps").EnumerateArray())
        {
            now = step.GetProperty("ms").GetInt64();

            // What arrives at a moment comes before the tick of that moment, which may be a step of its own.
            SilentUntil(now - 1, $"before step {index}");

            string expected = step.TryGetProperty("gives", out JsonElement given) ? string.Join(", ", given.EnumerateArray().Select(one => one.GetString())) : "";
            string actual = Shown(Apply(engine, step, now, ref ticked));
            Assert.True(expected == actual, $"{name}: step {index}, at {now} ms, gave [{actual}] and not [{expected}].");
            if (step.TryGetProperty("current", out JsonElement current))
            {
                StreamPosition position = new(current.GetProperty("ri").GetString(), current.GetProperty("se").GetString(), current.GetProperty("seq").GetInt64(), Number(current, "h"));
                Assert.True(position == engine.Current, $"{name}: after step {index}, at {now} ms, the client stands at {engine.Current} and not at {position}.");
            }

            index++;
        }

        // The tick of the last moment, when the last step is something that arrives.
        SilentUntil(now, "after the last step");

        // Every tick the trace does not mention gives nothing.
        void SilentUntil(long ms, string where)
        {
            while (ticked + TickMs <= ms)
            {
                ticked += TickMs;
                string gives = Shown(engine.Tick(ticked));
                Assert.True(gives.Length == 0, $"{name}: the tick at {ticked} ms, {where}, gave {gives}.");
            }
        }
    }

    private static IReadOnlyList<OrderingAction> Apply(OrderingEngine engine, JsonElement step, long now, ref long ticked)
    {
        if (step.TryGetProperty("event", out JsonElement @event))
        {
            EventEnvelope arrived = (EventEnvelope)Message("changed", @event) with { Size = (int)(Number(@event, "bytes") ?? 0) };
            return engine.ReceiveEvent(arrived, now);
        }

        if (step.TryGetProperty("snapshot", out JsonElement snapshot))
        {
            return engine.ReceiveSnapshot((SnapshotEnvelope)Message("$snapshot", snapshot), now);
        }

        if (step.TryGetProperty("resynced", out JsonElement sent))
        {
            return engine.ConfirmResynced(Text(sent, "ri"), Text(sent, "se"), Number(sent, "at"), now);
        }

        if (step.TryGetProperty("inSync", out _))
        {
            return engine.ConfirmInSync(now);
        }

        if (step.TryGetProperty("notGiven", out JsonElement from))
        {
            engine.HistoryNotGiven(from.GetInt64());
            return [];
        }

        if (step.TryGetProperty("joined", out _))
        {
            engine.ExpectBaseline(now);
            return [];
        }

        ticked = now;
        return engine.Tick(now);
    }

    /// <summary>The message as the wire has it, read by the client's own parser.</summary>
    private static InboxEnvelope Message(string type, JsonElement fields)
    {
        JsonObject message = JsonObject.Create(fields.Clone())!;
        message["t"] = type;
        message["room"] = "counter/r1";
        if (type == "$snapshot")
        {
            message["you"] = new JsonObject { ["player"] = "p", ["status"] = "online" };
            message["members"] = new JsonArray();
            if (message["missed"] is JsonArray missed)
            {
                message["missed"] = new JsonArray([.. missed.Select(position => new JsonObject { ["t"] = "said", ["h"] = position!.GetValue<long>() })]);
            }
        }

        Assert.True(InboxParser.TryParse(Encoding.UTF8.GetBytes(message.ToJsonString()), out InboxEnvelope? envelope), message.ToJsonString());
        return envelope;
    }

    private static OrderingOptions Options(JsonElement trace)
    {
        OrderingOptions defaults = new();
        return trace.TryGetProperty("options", out JsonElement options)
            ? new OrderingOptions
            {
                GapWait = Time("gapWaitMs", defaults.GapWait),
                SyncInterval = Time("syncIntervalMs", defaults.SyncInterval),
                SyncRetry = Time("syncRetryMs", defaults.SyncRetry),
                MaxBuffered = (int)(Number(options, "maxBuffered") ?? defaults.MaxBuffered),
                MaxBufferedBytes = Number(options, "maxBufferedBytes") ?? defaults.MaxBufferedBytes,
            }
            : defaults;

        TimeSpan Time(string name, TimeSpan otherwise) => Number(options, name) is { } ms ? TimeSpan.FromMilliseconds(ms) : otherwise;
    }

    private static string Shown(IReadOnlyList<OrderingAction> actions) => string.Join(", ", actions.Select(action => action switch
    {
        EventAction { Event: { } e } => $"event {e.Incarnation}/{e.Epoch}/{e.Seq}",
        SnapshotAction { Snapshot: { } s } given => string.Concat(given.Replayed.Select(kept => $"replayed {kept.Position}, ")) + $"snapshot {s.Incarnation}/{s.Epoch}/{s.At}{(given.HistoryGap ? " gap" : "")}",
        _ => "sync",
    }));

    private static string? Text(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) ? value.GetString() : null;

    private static long? Number(JsonElement element, string name) => element.TryGetProperty(name, out JsonElement value) ? value.GetInt64() : null;
}
