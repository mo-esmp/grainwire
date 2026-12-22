using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Reference = MessagePack.MessagePackSerializer;

namespace GrainWire.Tests;

/// <summary>The two conversions between JSON and MessagePack (src/Shared/MessagePack), as the gateway has them.</summary>
public sealed class MessagePackCodecTests
{
    /// <summary>A whole value for a format byte, as small as shows all its parts, or null for the byte that starts none.</summary>
    private static byte[]? Whole(byte code)
    {
        byte[] Fixed(int bodyLength) => [code, .. Enumerable.Repeat((byte)1, bodyLength)];
        byte[] Entries(int count) => [.. Enumerable.Repeat<byte[]>([0xa1, 0x61, 0x01], count).SelectMany(entry => entry)];

        return code switch
        {
            <= 0x7f or >= 0xe0 or 0xc0 or 0xc2 or 0xc3 => [code],
            <= 0x8f => [code, .. Entries(code & 0x0f)],
            <= 0x9f => Fixed(code & 0x0f),
            <= 0xbf => Fixed(code & 0x1f),
            0xc1 => null,
            0xc4 or 0xd9 => [code, 2, 1, 1],
            0xc5 or 0xda or 0xdc => [code, 0, 2, 1, 1],
            0xc6 or 0xdb or 0xdd => [code, 0, 0, 0, 2, 1, 1],
            0xc7 => [code, 2, 5, 1, 1],
            0xc8 => [code, 0, 2, 5, 1, 1],
            0xc9 => [code, 0, 0, 0, 2, 5, 1, 1],
            0xcc or 0xd0 => Fixed(1),
            0xcd or 0xd1 => Fixed(2),
            0xca or 0xce or 0xd2 => Fixed(4),
            0xcb or 0xcf or 0xd3 => Fixed(8),
            <= 0xd8 => Fixed(1 + (1 << (code - 0xd4))),
            0xde => [code, 0, 2, .. Entries(2)],
            0xdf => [code, 0, 0, 0, 2, .. Entries(2)],
        };
    }

    [Fact]
    public void Every_format_is_read_whole_and_is_malformed_when_cut_at_any_length()
    {
        for (int code = 0; code <= byte.MaxValue; code++)
        {
            byte[]? whole = Whole((byte)code);
            if (whole is null)
            {
                Assert.Equal(MessagePackConversion.Malformed, MessagePackSample.Convert([(byte)code, 1, 1, 1], out _, out _));
                Assert.False(MessagePackReader.TrySkip([(byte)code, 1, 1, 1], out _));
                continue;
            }

            for (int length = 0; length < whole.Length; length++)
            {
                Assert.Equal(MessagePackConversion.Malformed, MessagePackSample.Convert(whole.AsSpan(0, length), out _, out _));
                Assert.False(MessagePackReader.TrySkip(whole.AsSpan(0, length), out int none));
                Assert.Equal(0, none);
            }

            // Followed by more bytes, which are not the value's.
            byte[] followed = [.. whole, 0xc1, 0xc1];
            bool hasJson = MessagePackCode.KindOf((byte)code) is not (MessagePackKind.Binary or MessagePackKind.Extension);
            Assert.Equal(
                hasJson ? MessagePackConversion.Ok : MessagePackConversion.NotJson,
                MessagePackSample.Convert(followed, out _, out int consumed));
            Assert.Equal(hasJson ? whole.Length : 0, consumed);
            Assert.True(MessagePackReader.TrySkip(followed, out int skipped));
            Assert.Equal(whole.Length, skipped);
        }
    }

    [Theory]
    [InlineData("db")]
    [InlineData("c6")]
    [InlineData("c9")]
    [InlineData("dd")]
    [InlineData("df")]
    public void A_length_beyond_the_input_fails_without_an_allocation_of_that_size(string code)
    {
        byte[] input = Convert.FromHexString(code + "ffffffff" + new string('0', 32));
        MessagePackSample.Convert(input, out _, out _);
        long before = GC.GetAllocatedBytesForCurrentThread();
        MessagePackConversion result = MessagePackSample.Convert(input, out _, out _);
        bool skipped = MessagePackReader.TrySkip(input, out _);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(MessagePackConversion.Malformed, result);
        Assert.False(skipped);
        Assert.InRange(allocated, 0, 16 * 1024);
    }

    [Fact]
    public void Sixty_four_levels_are_converted_and_one_more_is_not_JSON()
    {
        byte[] allowed = [.. Enumerable.Repeat((byte)0x91, 63), 0x90];
        Assert.Equal(new string('[', 64) + new string(']', 64), MessagePackSample.ToJson(allowed));

        byte[] refused = [0x91, .. allowed];
        Assert.Equal(MessagePackConversion.NotJson, MessagePackSample.Convert(refused, out _, out _));
        Assert.True(MessagePackReader.TrySkip(refused, out int consumed));
        Assert.Equal(65, consumed);
    }

    [Fact]
    public void A_caller_may_allow_fewer_levels()
    {
        PooledBytes output = default;
        try
        {
            Assert.Equal(MessagePackConversion.Ok, MessagePackToJson.TryConvert([0x91, 0x90], ref output, 100, out _, maxDepth: 2));
            Assert.Equal(MessagePackConversion.NotJson, MessagePackToJson.TryConvert([0x91, 0x90], ref output, 100, out _, maxDepth: 1));
            Assert.Equal(MessagePackConversion.Ok, MessagePackToJson.TryConvert([0x01], ref output, 100, out _, maxDepth: 0));
        }
        finally
        {
            output.Dispose();
        }
    }

    [Fact]
    public void Any_depth_can_be_passed_over()
    {
        byte[] deep = [.. Enumerable.Repeat((byte)0x91, 1_000_000), 0xc0];
        Assert.True(MessagePackReader.TrySkip(deep, out int consumed));
        Assert.Equal(deep.Length, consumed);
        Assert.False(MessagePackReader.TrySkip(deep.AsSpan(0, deep.Length - 1), out _));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("12345")]
    [InlineData("null")]
    [InlineData("0.1")]
    [InlineData("\"abc\"")]
    [InlineData("\"a\\\"\\n\\u0001\"")]
    [InlineData("""{"a":[1,2,{"b":"c"}],"d":{}}""")]
    public void The_JSON_may_be_as_large_as_the_bound_and_no_larger(string json)
    {
        byte[] messagePack = MessagePackSample.FromJson(json);
        for (int bound = 0; bound < json.Length; bound++)
        {
            Assert.Equal(MessagePackConversion.TooLarge, MessagePackSample.Convert(messagePack, out _, out _, bound));
        }

        Assert.Equal(MessagePackConversion.Ok, MessagePackSample.Convert(messagePack, out string converted, out _, json.Length));
        Assert.Equal(json, converted);
    }

    [Fact]
    public void Both_conversions_add_to_what_the_buffer_holds_and_leave_it_alone_when_they_fail()
    {
        PooledBytes output = default;
        try
        {
            output.Append("head"u8);
            JsonToMessagePack.Convert("[1,\"a\"]"u8, ref output);
            Assert.Equal([(byte)'h', (byte)'e', (byte)'a', (byte)'d', 0x92, 0x01, 0xa1, 0x61], output.ToArray());

            output.Truncate(4);
            Assert.Equal(MessagePackConversion.Ok, MessagePackToJson.TryConvert([0x92, 0x01, 0xc0], ref output, 8, out _));
            Assert.Equal("head[1,null]", Encoding.UTF8.GetString(output.WrittenSpan));

            Assert.Equal(MessagePackConversion.Malformed, MessagePackToJson.TryConvert([0x92, 0x01, 0xc1], ref output, 8, out _));
            Assert.Equal(MessagePackConversion.TooLarge, MessagePackToJson.TryConvert([0x92, 0x01, 0xc0], ref output, 7, out _));
            JsonException? thrown = null;
            try
            {
                JsonToMessagePack.Convert("[1,2"u8, ref output);
            }
            catch (JsonException exception)
            {
                thrown = exception;
            }

            Assert.NotNull(thrown);
            Assert.Equal("head[1,null]", Encoding.UTF8.GetString(output.WrittenSpan));
        }
        finally
        {
            output.Dispose();
        }
    }

    [Fact]
    public void Random_bytes_never_throw_and_give_one_answer()
    {
        Random random = new(51);
        byte[] buffer = new byte[64];
        for (int i = 0; i < 200_000; i++)
        {
            Span<byte> input = buffer.AsSpan(0, random.Next(buffer.Length + 1));
            random.NextBytes(input);

            // Mostly small containers and short strings, since a random byte rarely starts something that goes on.
            for (int j = 0; j < input.Length; j++)
            {
                input[j] = random.Next(4) switch
                {
                    0 => (byte)(0x80 | random.Next(4)),
                    1 => (byte)(0x90 | random.Next(4)),
                    2 => (byte)(0xa0 | random.Next(3)),
                    _ => input[j],
                };
            }

            AssertOneAnswer(input);
        }
    }

    [Fact]
    public void Damaged_messages_never_throw_and_give_one_answer()
    {
        Random random = new(52);
        for (int i = 0; i < 20_000; i++)
        {
            byte[] messagePack = MessagePackSample.FromJson(MessagePackSample.RandomJson(random));
            messagePack[random.Next(messagePack.Length)] = (byte)random.Next(256);
            AssertOneAnswer(messagePack);
        }
    }

    /// <summary>Passing over a value and converting it must agree on whether it is malformed and where it ends.</summary>
    private static void AssertOneAnswer(ReadOnlySpan<byte> input)
    {
        MessagePackConversion result = MessagePackSample.Convert(input, out string json, out int consumed);
        bool wellFormed = MessagePackReader.TrySkip(input, out int skipped);
        switch (result)
        {
            case MessagePackConversion.Ok:
                Assert.True(wellFormed);
                Assert.Equal(skipped, consumed);
                using (JsonDocument.Parse(json))
                {
                }

                break;
            case MessagePackConversion.Malformed:
                Assert.False(wellFormed);
                break;
            default:
                Assert.Equal(MessagePackConversion.NotJson, result);
                break;
        }
    }

    [Fact]
    public void Random_documents_come_back_equal_and_their_MessagePack_byte_for_byte()
    {
        Random random = new(53);
        for (int i = 0; i < 5_000; i++)
        {
            string json = MessagePackSample.RandomJson(random);
            byte[] messagePack = MessagePackSample.FromJson(json);
            string back = MessagePackSample.ToJson(messagePack);
            MessagePackSample.AssertSame(json, back);
            Assert.Equal(messagePack, MessagePackSample.FromJson(back));
        }
    }

    [Fact]
    public void MessagePack_CSharp_reads_what_is_written_and_its_bytes_are_read()
    {
        Random random = new(54);
        for (int i = 0; i < 2_000; i++)
        {
            string json = MessagePackSample.RandomJson(random);

            // It writes most control characters without the escape that JSON requires.
            string read = Reference.ConvertToJson(MessagePackSample.FromJson(json))
                .Replace("\0", "\\u0000", StringComparison.Ordinal)
                .Replace("\u001f", "\\u001f", StringComparison.Ordinal);
            MessagePackSample.AssertSame(json, read);
            MessagePackSample.AssertSame(json, MessagePackSample.ToJson(Reference.ConvertFromJson(json)));
        }
    }

    [Fact]
    public void What_MessagePack_CSharp_writes_for_NET_values_is_read()
    {
        Dictionary<string, object?> value = new()
        {
            ["single"] = 0.1f,
            ["double"] = 0.1,
            ["long"] = long.MinValue,
            ["ulong"] = ulong.MaxValue,
            ["byte"] = (byte)200,
            ["text"] = new string('é', 300),
            ["none"] = null,
            ["list"] = new object[] { true, -5, "x" },
        };
        MessagePackSample.AssertSame(
            $$"""{"single":0.1,"double":0.1,"long":-9223372036854775808,"ulong":18446744073709551615,"byte":200,"text":"{{new string('é', 300)}}","none":null,"list":[true,-5,"x"]}""",
            MessagePackSample.ToJson(Reference.Serialize(value)));
    }

    [Theory]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(65535)]
    [InlineData(65536)]
    public void Containers_get_the_header_their_count_needs_also_inside_each_other(int count)
    {
        byte[] header = count switch
        {
            15 => [0x0f],
            16 => [0, 16],
            65535 => [0xff, 0xff],
            _ => [0, 1, 0, 0],
        };
        byte arrayCode = count switch { 15 => 0x9f, <= 65535 => 0xdc, _ => 0xdd };
        byte mapCode = count switch { 15 => 0x8f, <= 65535 => 0xde, _ => 0xdf };
        byte[] arrayHeader = count == 15 ? [arrayCode] : [arrayCode, .. header];
        byte[] mapHeader = count == 15 ? [mapCode] : [mapCode, .. header];

        string array = "[" + string.Join(',', Enumerable.Repeat("7", count)) + "]";
        string map = "{" + string.Join(',', Enumerable.Repeat("\"k\":7", count)) + "}";
        string json = $$"""{"a":{{array}},"b":[{{map}},1],"c":2}""";
        byte[] expected =
        [
            0x83, 0xa1, 0x61, .. arrayHeader, .. Enumerable.Repeat((byte)7, count),
            0xa1, 0x62, 0x92, .. mapHeader, .. Enumerable.Repeat<byte[]>([0xa1, 0x6b, 7], count).SelectMany(entry => entry), 1,
            0xa1, 0x63, 2,
        ];

        byte[] actual = MessagePackSample.FromJson(json);
        Assert.True(expected.AsSpan().SequenceEqual(actual));
        Assert.True(json == MessagePackSample.ToJson(actual));
    }

    [Fact]
    public void Wide_containers_around_wide_containers_keep_their_content_in_place()
    {
        string json = "1";
        for (int level = 0; level < 5; level++)
        {
            json = "[" + string.Join(',', Enumerable.Repeat("\"x\"", 16)) + "," + json + "," + "{" + string.Join(',', Enumerable.Repeat("\"k\":" + level, 17)) + "}]";
        }

        Assert.Equal(json, MessagePackSample.ToJson(MessagePackSample.FromJson(json)));
        Assert.Equal(json, Reference.ConvertToJson(MessagePackSample.FromJson(json)));
    }

    [Theory]
    [InlineData(65535, "da", "ffff")]
    [InlineData(65536, "db", "00010000")]
    public void Long_strings_get_the_header_their_length_needs(int length, string code, string size)
    {
        // Once as it is, and once escaped, when the text is far longer than what is written for it.
        string text = new('x', length);
        byte[] expected = [.. Convert.FromHexString(code + size), .. Encoding.UTF8.GetBytes(text)];
        Assert.True(expected.AsSpan().SequenceEqual(MessagePackSample.FromJson($"\"{text}\"")));
        Assert.True(expected.AsSpan().SequenceEqual(
            MessagePackSample.FromJson("\"" + string.Concat(Enumerable.Repeat("\\u0078", length)) + "\"")));
        Assert.True($"\"{text}\"" == MessagePackSample.ToJson(expected));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("{} {}")]
    [InlineData("1 2")]
    [InlineData("[1,2")]
    [InlineData("[1,]")]
    [InlineData("{\"a\"}")]
    [InlineData("// no\n1")]
    [InlineData("NaN")]
    [InlineData("01")]
    [InlineData("1e400")]
    [InlineData("-1e400")]
    [InlineData("\"\\ud83d\"")]
    [InlineData("\"\\ude00\\ud83d\"")]
    [InlineData("{\"\\ud83d\":1}")]
    public void What_is_not_one_JSON_value_or_cannot_be_carried_throws(string json)
    {
        Assert.ThrowsAny<JsonException>(() => MessagePackSample.FromJson(json));
    }

    [Theory]
    [InlineData("22ff22")]
    [InlineData("22c322")]
    [InlineData("22eda0bd22")]
    [InlineData("7b22ff223a317d")]
    public void Text_that_is_not_UTF_8_throws(string hex)
    {
        Assert.ThrowsAny<JsonException>(() => JsonToMessagePack.Convert(Convert.FromHexString(hex)));
    }

    [Fact]
    public void JSON_may_have_512_levels()
    {
        string json = new string('[', 512) + new string(']', 512);
        Assert.Equal([.. Enumerable.Repeat((byte)0x91, 511), 0x90], MessagePackSample.FromJson(json));
        Assert.ThrowsAny<JsonException>(() => MessagePackSample.FromJson($"[{json}]"));
    }

    [Fact]
    public void Text_is_written_as_it_is_except_what_JSON_does_not_allow_in_a_string()
    {
        Assert.Equal(
            "\"é漢😀<>&'+/\u007f\\\"\\\\\\b\\t\\n\\f\\r\\u0000\\u001F\"",
            MessagePackSample.ToJson(MessagePackSample.FromJson("\"é漢😀<>&'+/\u007f\\\"\\\\\\b\\t\\n\\f\\r\\u0000\\u001f\"")));
    }

    [Fact]
    public void Floats_are_written_with_the_fewest_digits_that_give_them_back()
    {
        Random random = new(55);
        byte[] single = new byte[5];
        byte[] @double = new byte[9];
        for (int i = 0; i < 50_000; i++)
        {
            random.NextBytes(single);
            random.NextBytes(@double);
            single[0] = MessagePackCode.Float32;
            @double[0] = MessagePackCode.Float64;
            float small = BinaryPrimitives.ReadSingleBigEndian(single.AsSpan(1));
            double large = BinaryPrimitives.ReadDoubleBigEndian(@double.AsSpan(1));
            if (float.IsFinite(small))
            {
                string json = MessagePackSample.ToJson(single);
                Assert.Equal(small.ToString("R", CultureInfo.InvariantCulture), json);
                Assert.Equal(small, float.Parse(json, CultureInfo.InvariantCulture));
            }

            if (double.IsFinite(large))
            {
                string json = MessagePackSample.ToJson(@double);
                Assert.Equal(large.ToString("R", CultureInfo.InvariantCulture), json);
                Assert.Equal(large, double.Parse(json, CultureInfo.InvariantCulture));
            }
        }
    }
}
