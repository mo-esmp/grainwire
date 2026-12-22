using System.Buffers;
using System.Text;

namespace GrainWire.Bench.Tests;

public class MessagePackWireTests
{
    private const string Said = """{"t":"said","room":"bench/a","ri":"c1a0","se":"7f30","seq":42,"h":1007,"d":{"ts":638012345678901234,"pad":"pp","mark":"big-0"}}""";

    private const string Snapshot = """
        {"t":"$snapshot","room":"bench/a","ri":"c1a0","se":"9b21","at":0,"h":1010,"after":1004,"missed":[{"t":"said","h":1005,"d":{"mark":"big-1"}},{"t":"said","h":1009}],"gap":true,"d":{"value":3},"members":[]}
        """;

    [Theory]
    [InlineData(Said)]
    [InlineData(Snapshot)]
    [InlineData("""{"t":"$reply","room":"bench/a","cmd":"abc-1","status":"ok"}""")]
    public void A_message_reads_the_same_in_both_formats(string json)
    {
        byte[] text = Encoding.UTF8.GetBytes(json);
        InboxMessage expected = InboxMessage.Parse(text);
        InboxMessage actual = MessagePackWire.Parse(new ReadOnlySequence<byte>(MessagePackWire.FromJson(text)));

        // The two lists are compared by their items, the rest by value.
        Assert.Equal(expected.MissedH, actual.MissedH);
        Assert.Equal(expected.MissedMarks, actual.MissedMarks);
        Assert.Equal(expected with { MissedH = [], MissedMarks = [] }, actual with { MissedH = [], MissedMarks = [] });
    }

    [Fact]
    public void A_message_in_several_segments_is_read_whole()
    {
        byte[] messagePack = MessagePackWire.FromJson(Encoding.UTF8.GetBytes(Said));
        Segment first = new(messagePack.AsMemory(0, 7));
        Segment last = first.Append(messagePack.AsMemory(7));
        InboxMessage message = MessagePackWire.Parse(new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length));
        Assert.Equal("said", message.Type);
        Assert.Equal(638012345678901234, message.Ts);
        Assert.Equal("big-0", message.Mark);
    }

    [Fact]
    public void What_is_not_one_MessagePack_value_is_an_error_and_not_a_message()
    {
        byte[] messagePack = MessagePackWire.FromJson(Encoding.UTF8.GetBytes(Said));
        Assert.Throws<InvalidDataException>(() => MessagePackWire.Parse(new ReadOnlySequence<byte>(messagePack.AsMemory(0, messagePack.Length - 1))));
        Assert.Throws<InvalidDataException>(() => MessagePackWire.Parse(new ReadOnlySequence<byte>([.. messagePack, 0xc0])));
        Assert.Throws<InvalidDataException>(() => MessagePackWire.Parse(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(Said))));
    }

    [Fact]
    public void This_version_of_the_repository_has_MessagePack()
    {
        Assert.True(MessagePackWire.Built);
        Assert.NotNull(MessagePackWire.GatewayOption);
        Assert.True(LoadOptions.MessagePackBuilt);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            Segment next = new(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }
}
