using System.Text;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>Reading a message field by field, the writers of integers and headers, and the buffer they fill.</summary>
public sealed class MessagePackReaderTests
{
    [Fact]
    public void A_message_is_read_field_by_field()
    {
        MessagePackReader reader = new(MessagePackSample.FromJson("""{"cmd":"0b6e","noreply":true,"seq":300,"d":{"a":[1]},"x":null}"""));
        Assert.Equal(MessagePackKind.Map, reader.PeekKind());
        Assert.True(reader.TryReadMapHeader(out int count));
        Assert.Equal(5, count);

        Assert.True(reader.TryReadString(out ReadOnlySpan<byte> name));
        Assert.Equal("cmd", Encoding.UTF8.GetString(name));
        Assert.True(reader.TryReadString(out ReadOnlySpan<byte> command));
        Assert.Equal("0b6e", Encoding.UTF8.GetString(command));
        Assert.True(reader.TrySkip());
        Assert.True(reader.TryReadBoolean(out bool noReply));
        Assert.True(noReply);
        Assert.True(reader.TrySkip());
        Assert.True(reader.TryReadInteger(out long seq));
        Assert.Equal(300, seq);
        Assert.True(reader.TrySkip());

        // A value inside is converted from what remains, and passed over by what that took.
        PooledBytes data = default;
        try
        {
            Assert.Equal(MessagePackConversion.Ok, MessagePackToJson.TryConvert(reader.Remaining, ref data, 100, out int consumed));
            Assert.Equal("""{"a":[1]}""", Encoding.UTF8.GetString(data.WrittenSpan));
            reader.Advance(consumed);
        }
        finally
        {
            data.Dispose();
        }

        Assert.True(reader.TrySkip());
        Assert.True(reader.TryReadNil());
        Assert.Equal(MessagePackKind.End, reader.PeekKind());
        Assert.True(reader.Remaining.IsEmpty);
        Assert.False(reader.TrySkip());
    }

    [Fact]
    public void A_read_of_another_kind_fails_and_consumes_nothing()
    {
        foreach (string json in (string[])["null", "true", "1", "0.5", "\"a\"", "[1]", "{\"a\":1}"])
        {
            byte[] input = MessagePackSample.FromJson(json);
            MessagePackReader reader = new(input);
            MessagePackKind kind = reader.PeekKind();
            Assert.Equal(kind == MessagePackKind.Nil, new MessagePackReader(input).TryReadNil());
            Assert.Equal(kind == MessagePackKind.Boolean, new MessagePackReader(input).TryReadBoolean(out _));
            Assert.Equal(kind == MessagePackKind.Integer, new MessagePackReader(input).TryReadInteger(out _));
            Assert.Equal(kind == MessagePackKind.Integer, new MessagePackReader(input).TryReadUnsignedInteger(out _));
            Assert.Equal(kind == MessagePackKind.Float, new MessagePackReader(input).TryReadDouble(out _));
            Assert.Equal(kind == MessagePackKind.String, new MessagePackReader(input).TryReadString(out _));
            Assert.Equal(kind == MessagePackKind.Array, new MessagePackReader(input).TryReadArrayHeader(out _));
            Assert.Equal(kind == MessagePackKind.Map, new MessagePackReader(input).TryReadMapHeader(out _));

            Assert.False(reader.TryReadSingle(out _));
            if (kind != MessagePackKind.String)
            {
                Assert.False(reader.TryReadString(out _));
            }

            if (kind != MessagePackKind.Integer)
            {
                Assert.False(reader.TryReadInteger(out _));
            }

            Assert.Equal(0, reader.Consumed);
        }
    }

    [Theory]
    [InlineData("cc80", 128)]
    [InlineData("cdffff", 65535)]
    [InlineData("ceffffffff", 4294967295)]
    [InlineData("cf7fffffffffffffff", long.MaxValue)]
    [InlineData("d080", -128)]
    [InlineData("d17fff", 32767)]
    [InlineData("d18000", -32768)]
    [InlineData("d2ffffffff", -1)]
    [InlineData("d38000000000000000", long.MinValue)]
    [InlineData("d30000000000000001", 1)]
    [InlineData("7f", 127)]
    [InlineData("e0", -32)]
    public void An_integer_is_read_in_every_form(string hex, long expected)
    {
        MessagePackReader reader = new(Convert.FromHexString(hex));
        Assert.True(reader.TryReadInteger(out long value));
        Assert.Equal(expected, value);
        Assert.Equal(hex.Length / 2, reader.Consumed);

        MessagePackReader unsigned = new(Convert.FromHexString(hex));
        Assert.Equal(expected >= 0, unsigned.TryReadUnsignedInteger(out ulong same));
        Assert.Equal(expected >= 0 ? (ulong)expected : 0, same);
    }

    [Fact]
    public void An_integer_beyond_a_long_can_be_told_from_one_that_is_cut_short()
    {
        MessagePackReader large = new(Convert.FromHexString("cf8000000000000000"));
        Assert.False(large.TryReadInteger(out _));
        Assert.Equal(0, large.Consumed);
        Assert.Equal(MessagePackKind.Integer, large.PeekKind());
        Assert.True(large.TryReadUnsignedInteger(out ulong value));
        Assert.Equal(1UL << 63, value);

        MessagePackReader passed = new(Convert.FromHexString("cf8000000000000000"));
        Assert.True(passed.TrySkip());

        MessagePackReader cut = new(Convert.FromHexString("cf80000000000000"));
        Assert.Equal(MessagePackKind.Integer, cut.PeekKind());
        Assert.False(cut.TryReadInteger(out _));
        Assert.False(cut.TrySkip());
        Assert.Equal(0, cut.Consumed);
    }

    [Fact]
    public void A_map_that_claims_more_entries_than_there_are_bytes_fails_at_its_header()
    {
        MessagePackReader reader = new(Convert.FromHexString("dfffffffffa16101"));
        Assert.Equal(MessagePackKind.Map, reader.PeekKind());
        Assert.False(reader.TryReadMapHeader(out int count));
        Assert.Equal(0, count);
        Assert.Equal(0, reader.Consumed);
    }

    [Fact]
    public void Integers_are_written_in_the_length_that_is_foretold_and_read_back()
    {
        Span<byte> buffer = stackalloc byte[MessagePackCode.MaxHeaderLength];
        foreach (long value in MessagePackSample.Boundaries)
        {
            int written = MessagePackCode.WriteInteger(buffer, value);
            Assert.Equal(MessagePackCode.IntegerLength(value), written);
            MessagePackReader reader = new(buffer[..written]);
            Assert.True(reader.TryReadInteger(out long read));
            Assert.Equal(value, read);
            Assert.Equal(written, reader.Consumed);
        }

        Assert.Equal(9, MessagePackCode.WriteInteger(buffer, ulong.MaxValue));
        Assert.Equal("cfffffffffffffffff", Convert.ToHexStringLower(buffer));
    }

    [Fact]
    public void Headers_are_written_in_the_smallest_form()
    {
        Assert.Equal("80", Header(MessagePackCode.WriteMapHeader, 0));
        Assert.Equal("8f", Header(MessagePackCode.WriteMapHeader, 15));
        Assert.Equal("de0010", Header(MessagePackCode.WriteMapHeader, 16));
        Assert.Equal("df00010000", Header(MessagePackCode.WriteMapHeader, 65536));
        Assert.Equal("9f", Header(MessagePackCode.WriteArrayHeader, 15));
        Assert.Equal("dcffff", Header(MessagePackCode.WriteArrayHeader, 65535));
        Assert.Equal("dd00010000", Header(MessagePackCode.WriteArrayHeader, 65536));
        foreach ((int length, string expected) in ((int, string)[])[(0, "a0"), (31, "bf"), (32, "d920"), (255, "d9ff"), (256, "da0100"), (65535, "daffff"), (65536, "db00010000")])
        {
            Assert.Equal(expected, Header(MessagePackCode.WriteStringHeader, length));
            Assert.Equal(expected.Length / 2, MessagePackCode.StringHeaderLength(length));
        }
    }

    private static string Header(HeaderWriter write, int count)
    {
        byte[] buffer = new byte[MessagePackCode.MaxHeaderLength];
        return Convert.ToHexStringLower(buffer.AsSpan(0, write(buffer, count)));
    }

    private delegate int HeaderWriter(Span<byte> destination, int count);

    [Fact]
    public void The_buffer_grows_opens_gaps_and_starts_again_after_its_disposal()
    {
        PooledBytes buffer = default;
        try
        {
            Assert.Equal(0, buffer.Length);
            Assert.Empty(buffer.ToArray());
            byte[] expected = new byte[10_000];
            new Random(56).NextBytes(expected);
            foreach (byte value in expected)
            {
                buffer.Append(value);
            }

            Assert.Equal(expected, buffer.ToArray());

            buffer.InsertGap(5, 100_000);
            Assert.Equal(expected[..5], buffer.WrittenSpan[..5].ToArray());
            Assert.Equal(expected[5..], buffer.WrittenSpan[100_005..].ToArray());

            buffer.Truncate(3);
            Assert.Equal(expected[..3], buffer.ToArray());
            buffer.Dispose();
            Assert.Equal(0, buffer.Length);
            buffer.Append("again"u8);
            Assert.Equal("again", Encoding.UTF8.GetString(buffer.WrittenSpan));
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Fact]
    public void The_buffer_gives_the_same_room_as_memory_for_a_writer_that_takes_memory()
    {
        PooledBytes buffer = default;
        try
        {
            Assert.True(buffer.WrittenMemory.IsEmpty);
            byte[] expected = new byte[10_000];
            new Random(57).NextBytes(expected);
            for (int start = 0; start < expected.Length; start += 1000)
            {
                Memory<byte> room = buffer.GetMemory(1000);
                Assert.True(room.Length >= 1000);
                expected.AsMemory(start, 1000).CopyTo(room);
                buffer.Advance(1000);
            }

            Assert.Equal(expected, buffer.WrittenMemory.ToArray());
        }
        finally
        {
            buffer.Dispose();
        }
    }
}
