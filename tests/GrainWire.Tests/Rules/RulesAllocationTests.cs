using System.Buffers;
using System.Net;
using System.Text;
using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;
using Xunit.Abstractions;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// What grows with the state is paid for once: a request with a large state is written from the stored bytes into a
/// pooled buffer, and a decision with one is read into a pooled buffer and copied out once, into the array the room
/// stores. Measured on one thread: the handler answers at once, so a whole call runs on the test's thread.
/// </summary>
[Collection(MetricsAllocationCollection.Name)]
public sealed class RulesAllocationTests(ITestOutputHelper output)
{
    private const int StateBytes = 100_000;
    private const int Calls = 20;

    private static byte[] LargeState() => Encoding.UTF8.GetBytes("\"" + new string('x', StateBytes - 2) + "\"");

    private static RulesClient Client(HttpMessageHandler handler) =>
        new("chess", new RulesOptions { Url = new Uri("http://rules.test/decide"), SigningSecret = RulesRooms.Secret },
            handler, ArrayPool<byte>.Shared, TimeProvider.System);

    private static RulesRequest Request(byte[]? state) =>
        new("chess", "r1", DateTimeOffset.UtcNow, state, null, new RulesInput("command") { Player = "alice", Name = "move", Data = "{}"u8.ToArray() });

    private static long PerCall(Action call)
    {
        // Twice first, so that the code is compiled and the pool holds the arrays before the bytes are counted.
        call();
        call();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < Calls; i++)
        {
            call();
        }

        return (GC.GetAllocatedBytesForCurrentThread() - before) / Calls;
    }

    [Fact]
    public void Building_and_sending_a_request_with_a_100_KB_state_allocates_no_copy_of_the_state()
    {
        byte[] state = LargeState();
        WritingHandler handler = new(_ => """{"state":1}"""u8.ToArray());
        using RulesClient client = Client(handler);

        long perCall = PerCall(() =>
        {
            Task<RulesDecision> call = client.DecideAsync(Request(state));
            Assert.True(call.IsCompletedSuccessfully, "The call did not complete on the test's thread.");
            call.Result.Dispose();
        });

        output.WriteLine($"Bytes allocated per call: {perCall}");
        Assert.InRange(handler.LastLength, state.Length, state.Length + 200);
        Assert.InRange(perCall, 1, StateBytes / 10);
    }

    [Fact]
    public void Reading_and_applying_a_decision_with_a_100_KB_state_allocates_one_copy_of_it()
    {
        byte[] answer = Encoding.UTF8.GetBytes("{\"state\":" + Encoding.UTF8.GetString(LargeState()) + ",\"views\":{}}");
        WritingHandler handler = new(_ => answer);
        using RulesClient client = Client(handler);

        long perCall = PerCall(() =>
        {
            Task<RulesDecision> call = client.DecideAsync(Request("""{"small":1}"""u8.ToArray()));
            Assert.True(call.IsCompletedSuccessfully, "The call did not complete on the test's thread.");
            using RulesDecision decision = call.Result;

            // What the room keeps of it: the exact bytes of the state, copied once.
            byte[] stored = RulesDecision.Copy(decision.State);
            Assert.Equal(StateBytes, stored.Length);
        });

        output.WriteLine($"Bytes allocated per call: {perCall}");
        Assert.InRange(perCall, StateBytes, StateBytes + StateBytes / 10);
    }

    /// <summary>Writes the request to nowhere, as a connection would, and answers at once.</summary>
    private sealed class WritingHandler(Func<HttpRequestMessage, byte[]> answer) : HttpMessageHandler
    {
        public long LastLength { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Task copy = request.Content!.CopyToAsync(Stream.Null, cancellationToken);
            Assert.True(copy.IsCompletedSuccessfully);
            LastLength = request.Content.Headers.ContentLength ?? -1;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(answer(request)) });
        }
    }
}
