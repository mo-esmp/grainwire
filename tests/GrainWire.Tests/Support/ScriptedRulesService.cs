using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;

namespace GrainWire.Tests.Support;

/// <summary>
/// A rules service played by the tests: the handler every rules test room type calls through
/// (<c>RulesOptions.HandlerFactory</c>). Each room id has a script of its own, so tests that share the cluster do not
/// see each other's calls.
/// </summary>
public sealed class ScriptedRulesService : HttpMessageHandler
{
    private static readonly ConcurrentDictionary<string, RulesScript> s_scripts = new();

    /// <summary>The script of a room, made the first time it is asked for.</summary>
    public static RulesScript For(RoomAddress room) => s_scripts.GetOrAdd(room.Id, _ => new RulesScript());

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers.Concat(request.Content.Headers))
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        RulesCall call = new(request.RequestUri!, body, headers);
        if (!s_scripts.TryGetValue(call.RoomId, out RulesScript? script))
        {
            return RulesScript.Answer($"{{\"error\":\"no script for room {call.RoomId}\"}}", HttpStatusCode.InternalServerError);
        }

        script.Record(call);
        return await script.Responder(call, cancellationToken);
    }
}

/// <summary>One request the service received.</summary>
public sealed class RulesCall(Uri url, byte[] body, IReadOnlyDictionary<string, string> headers)
{
    public Uri Url { get; } = url;

    public byte[] Body { get; } = body;

    public string Json { get; } = Encoding.UTF8.GetString(body);

    public IReadOnlyDictionary<string, string> Headers { get; } = headers;

    public JsonElement Request { get; } = JsonDocument.Parse(body).RootElement;

    public string RoomId => Request.GetProperty("roomId").GetString()!;

    public JsonElement Input => Request.GetProperty("input");

    public string Kind => Input.GetProperty("kind").GetString()!;

    public string? Name => Input.TryGetProperty("name", out JsonElement name) ? name.GetString() : null;

    public string? Player => Input.TryGetProperty("player", out JsonElement player) ? player.GetString() : null;

    /// <summary>The stored state the request carried, as JSON text, or null for none.</summary>
    public string? State => Request.TryGetProperty("state", out JsonElement state) ? state.GetRawText() : null;

    /// <summary>
    /// The request with its room type, room id and time set to those of the golden files, so that it can be compared
    /// with one byte for byte.
    /// </summary>
    public string AsGolden()
    {
        string head = $"{{\"version\":1,\"roomType\":{JsonSerializer.Serialize(Request.GetProperty("roomType").GetString())},\"roomId\":\"{RoomId}\",\"now\":{Request.GetProperty("now").GetRawText()}";
        Assert.StartsWith(head, Json, StringComparison.Ordinal);
        return "{\"version\":1,\"roomType\":\"chess\",\"roomId\":\"e31afe825def5fdb31ea2a402666498e\",\"now\":\"2026-12-21T10:00:00+00:00\"" + Json[head.Length..];
    }
}

/// <summary>
/// What the service of one room answers, and the calls it got. By default it answers with <see cref="Decide"/>.
/// </summary>
public sealed class RulesScript
{
    private readonly List<RulesCall> _calls = [];

    public RulesScript() => Responder = (call, _) => Task.FromResult(Answer(Decide(call)));

    /// <summary>The decision for a call, as JSON text. By default the state is kept, or made for a new room.</summary>
    public Func<RulesCall, string> Decide { get; set; } = call => $"{{\"state\":{call.State ?? "{}"}}}";

    /// <summary>The whole answer. Set it for what <see cref="Decide"/> cannot say: a status, a slow body.</summary>
    public Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> Responder { get; set; }

    public List<RulesCall> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public List<RulesCall> CallsOf(string kind) => [.. Calls.Where(c => c.Kind == kind)];

    internal void Record(RulesCall call)
    {
        lock (_calls)
        {
            _calls.Add(call);
        }
    }

    /// <summary>Waits until the service has had <paramref name="count"/> calls of a kind; fails after 10 seconds.</summary>
    public async Task<List<RulesCall>> WaitFor(string kind, int count = 1)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            List<RulesCall> calls = CallsOf(kind);
            if (calls.Count >= count)
            {
                return calls;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for {count} '{kind}' calls. Got: {string.Join(", ", Calls.Select(c => c.Kind))}");
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Makes the service fail every <c>left</c> input with status 503, and answer everything else, until the returned
    /// action is called.
    /// </summary>
    public Action FailDepartures()
    {
        Func<RulesCall, CancellationToken, Task<HttpResponseMessage>> normal = Responder;
        bool failing = true;
        Responder = (call, cancellationToken) => call.Kind == "left" && Volatile.Read(ref failing)
            ? Task.FromResult(Answer("{}", HttpStatusCode.ServiceUnavailable))
            : normal(call, cancellationToken);
        return () => Volatile.Write(ref failing, false);
    }

    public static HttpResponseMessage Answer(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>
    /// An answer with a byte that is not UTF-8 (0xFF) in the place of each <c>?</c> of <paramref name="json"/>.
    /// </summary>
    public static HttpResponseMessage AnswerNotUtf8(string json) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(NotUtf8(json)) };

    /// <summary>The bytes of <paramref name="json"/>, with 0xFF in the place of each <c>?</c>.</summary>
    public static byte[] NotUtf8(string json) => [.. Encoding.UTF8.GetBytes(json).Select(b => b == (byte)'?' ? (byte)0xFF : b)];
}
