using System.Text;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;

namespace GrainWire.Tests;

/// <summary>
/// What the gateway reads from a client's message. The two readers are held to one table, so that a client gets the
/// same answer to the same message in either format; below it is what only one of the formats can say.
/// </summary>
public sealed class ClientMessageTests
{
    private const int Limit = 64;
    private const string NotJson = " holds a value that JSON has no form for: binary, an extension type, a key that is not a string, NaN or an infinity, or too many levels.";
    private const string TooLarge = " is larger than the gateway accepts once it is JSON.";

    private static readonly string s_id128 = new('i', 128);
    private static readonly string s_wide128 = new('漢', 128);
    private static readonly string s_pairs64 = string.Concat(Enumerable.Repeat("😀", 64));

    /// <summary>A message as JSON, and the fields that are read from it; null when it is malformed.</summary>
    public static TheoryData<string, string?> Messages => new()
    {
        { """{}""", "" },
        { """{"cmd":"c1","ri":"c1a0","se":"9b21","seq":7,"d":{"a":[1,"x"]}}""", """cmd=c1 ri=c1a0 se=9b21 seq=7 d={"a":[1,"x"]}""" },
        { """{"cmd":"c1","create":true,"options":{"start":5},"data":"guest"}""", """cmd=c1 options={"start":5} data="guest" create""" },
        { """{"cmd":"c1","h":0,"before":1,"limit":100}""", "cmd=c1 h=0 before=1 limit=100" },
        { """{"h":9223372036854775807,"before":9223372036854775807,"limit":1}""", "h=9223372036854775807 before=9223372036854775807 limit=1" },
        { """{"unknown":{"cmd":"no"},"cmd":"c1","":[[]],"Cmd":"other"}""", "cmd=c1" },

        // Flags are true only for the boolean.
        { """{"noreply":true,"create":true}""", "noreply create" },
        { """{"noreply":false,"create":false}""", "" },
        { """{"noreply":1,"create":"true"}""", "" },
        { """{"noreply":null,"create":{}}""", "" },

        // A text of the wrong kind or length is absent.
        { """{"cmd":"","ri":"","se":""}""", "" },
        { """{"cmd":1,"ri":[],"se":true}""", "" },
        { """{"cmd":null,"ri":null,"se":null}""", "" },
        { $$"""{"cmd":"{{s_id128}}"}""", "cmd=" + s_id128 },
        { $$"""{"cmd":"{{s_id128}}i"}""", "" },
        { $$"""{"cmd":"{{s_wide128}}"}""", "cmd=" + s_wide128 },
        { $$"""{"cmd":"{{s_wide128}}x"}""", "" },
        { $$"""{"cmd":"{{s_pairs64}}"}""", "cmd=" + s_pairs64 },
        { $$"""{"cmd":"{{s_pairs64}}x"}""", "" },
        { $$"""{"ri":"{{new string('r', 64)}}","se":"{{new string('s', 65)}}"}""", "ri=" + new string('r', 64) },

        // A seq that is no whole number is -1, which asks for a snapshot.
        { """{"seq":-5}""", "seq=-5" },
        { """{"seq":null}""", "seq=-1" },
        { """{"seq":1.5}""", "seq=-1" },
        { """{"seq":"7"}""", "seq=-1" },
        { """{"seq":9223372036854775808}""", "seq=-1" },

        // A history number that is not in its range is an error of the client's, and null is absent.
        { """{"h":null,"before":null,"limit":null}""", "" },
        { """{"h":-1}""", "bad-number" },
        { """{"h":1.5}""", "bad-number" },
        { """{"h":9223372036854775808}""", "bad-number" },
        { """{"before":0}""", "bad-number" },
        { """{"before":"3"}""", "bad-number" },
        { """{"limit":0}""", "bad-number" },
        { """{"limit":101}""", "bad-number" },
        { """{"limit":{}}""", "bad-number" },

        // The last of a repeated field counts, but a bad number is not taken back.
        { """{"cmd":"c1","cmd":"c2","d":1,"d":2}""", "cmd=c2 d=2" },
        { """{"cmd":"c1","cmd":3}""", "" },
        { """{"noreply":true,"noreply":null}""", "" },
        { """{"h":-1,"h":4}""", "h=4 bad-number" },
        { """{"h":4,"h":null}""", "" },
        { """{"d":1,"d":null}""", "" },

        // The payloads are not looked at.
        { """{"d":null,"options":null,"data":null}""", "" },
        { """{"d":false,"options":0,"data":""}""", "d=false options=0 data=\"\"" },
        { """{"d":[[[1.5,-3]],{"":null}]}""", """d=[[[1.5,-3]],{"":null}]""" },

        // Not an object.
        { "null", null },
        { "[]", null },
        { "\"cmd\"", null },
        { "7", null },
    };

    private static byte[] Hex(string hex) => Convert.FromHexString(hex.Replace(" ", "", StringComparison.Ordinal));

    /// <summary>What was read, as text: one word for each field that is set.</summary>
    private static string? Read(byte[] payload, WireFormat format)
    {
        bool read = ClientMessage.TryParse(payload, format, Limit, out ClientMessage message);
        string? target = ClientMessage.ReplyTarget(payload, format);

        // A refusal that does not read the message whole answers the command the message names, and no other.
        Assert.Equal(read && !message.NoReply ? message.CommandId : null, target);
        if (!read)
        {
            return null;
        }

        List<string> fields = [];
        void Add(string name, object? value)
        {
            if (value is not null)
            {
                fields.Add($"{name}={(value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : value)}");
            }
        }

        Add("cmd", message.CommandId);
        Add("ri", message.Incarnation);
        Add("se", message.Epoch);
        Add("seq", message.Seq == 0 ? null : message.Seq);
        Add("h", message.History);
        Add("before", message.Before);
        Add("limit", message.Limit);
        Add("d", message.Data);
        Add("options", message.Options);
        Add("data", message.JoinData);
        if (message.NoReply)
        {
            fields.Add("noreply");
        }

        if (message.Create)
        {
            fields.Add("create");
        }

        if (message.BadHistoryNumber)
        {
            fields.Add("bad-number");
        }

        Add("bad", message.BadData);
        return string.Join(' ', fields);
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void A_message_is_read_the_same_in_both_formats(string json, string? expected)
    {
        Assert.Equal(expected, Read(Encoding.UTF8.GetBytes(json), WireFormat.Json));
        Assert.Equal(expected, Read(MessagePackSample.FromJson(json), WireFormat.MessagePack));
    }

    [Theory]
    [InlineData(WireFormat.Json)]
    [InlineData(WireFormat.MessagePack)]
    internal void An_empty_payload_is_a_message_with_no_field(WireFormat format) => Assert.Equal("", Read([], format));

    [Theory]
    [InlineData("{")]
    [InlineData("""{"cmd":"c1"} x""")]
    [InlineData("""{"cmd":"c1"}{}""")]
    [InlineData("""{"cmd":"c1",}""")]
    [InlineData("""{"cmd":"c1","d":nonsense}""")]
    [InlineData("\u0081")]
    public void Text_that_is_not_one_JSON_object_is_malformed(string payload) =>
        Assert.Null(Read(Encoding.UTF8.GetBytes(payload), WireFormat.Json));

    /// <summary>System.Text.Json finds these only when a string is taken out of the document, and with another exception than for bad JSON.</summary>
    [Theory]
    [InlineData("cmd", "\xff")]
    [InlineData("cmd", "a\xc3")]
    [InlineData("ri", "\xff")]
    [InlineData("se", "\xff")]
    [InlineData("d", "\xff")]
    [InlineData("data", "\xff")]
    [InlineData("unknown", "\xff")]
    [InlineData("cmd", """\ud800""")]
    [InlineData("ri", """\udc00""")]
    [InlineData("se", """\ud800x""")]
    [InlineData("""\ud800""", "x")]
    public void JSON_with_a_string_that_is_no_text_is_malformed(string name, string value)
    {
        // Latin1, so that a character is the byte it names.
        byte[] payload = Encoding.Latin1.GetBytes($$"""{"{{name}}":"{{value}}","noreply":false}""");

        Assert.Null(Read(payload, WireFormat.Json));
    }

    [Fact]
    public void Half_a_surrogate_pair_in_the_escapes_of_a_payload_is_passed_on_to_the_room() =>
        Assert.Equal("""cmd=c1 d="\ud800" """.Trim(), Read("""{"cmd":"c1","d":"\ud800"}"""u8.ToArray(), WireFormat.Json));

    [Theory]
    [InlineData("80", "")]
    [InlineData("de 0001 a3636d64 a163", "cmd=c")]                       // map 16
    [InlineData("df 00000001 d903636d64 da000163", "cmd=c")]             // map 32, str 8, str 16
    [InlineData("81 a3736571 d30000000000000007", "seq=7")]              // seq, int 64
    [InlineData("81 a3736571 cf0000000000000007", "seq=7")]              // seq, uint 64
    [InlineData("81 a3736571 cfffffffffffffffff", "seq=-1")]             // more than a long
    [InlineData("81 a3736571 cb4014000000000000", "seq=-1")]             // 5 as a float is no whole number, as 5.0 is none in JSON
    [InlineData("81 a168 ca40a00000", "bad-number")]
    [InlineData("81 a168 cf8000000000000000", "bad-number")]
    [InlineData("81 a168 c0", "")]
    [InlineData("81 a3636d64 c4 01 63", "")]                             // cmd in binary
    [InlineData("82 a178 c70105ff a3636d64 a163", "cmd=c")]              // an extension type in an unknown field
    [InlineData("82 a178 81 01 02 a3636d64 a163", "cmd=c")]              // a map with a number for a key in an unknown field
    [InlineData("82 a178 cb7ff8000000000000 a3636d64 a163", "cmd=c")]    // NaN in an unknown field
    public void MessagePack_in_any_form_a_library_may_choose_is_read(string hex, string expected) =>
        Assert.Equal(expected, Read(Hex(hex), WireFormat.MessagePack));

    [Theory]
    [InlineData("82 a164 c40101 a3636d64 a163", "d" + NotJson)]          // binary, and the cmd is behind it
    [InlineData("82 a3636d64 a163 a164 d60000000000", "d" + NotJson)]    // a timestamp
    [InlineData("82 a164 cb7ff0000000000000 a3636d64 a163", "d" + NotJson)]
    [InlineData("82 a164 81 01 02 a3636d64 a163", "d" + NotJson)]
    [InlineData("82 a76f7074696f6e73 91 c400 a3636d64 a163", "options" + NotJson)]
    [InlineData("82 a464617461 91 c400 a3636d64 a163", "data" + NotJson)]
    [InlineData("82 01 02 a3636d64 a163", "Every key of the message must be a string.")]
    [InlineData("82 c0 02 a3636d64 a163", "Every key of the message must be a string.")]
    [InlineData("83 a164 c400 a164 01 a3636d64 a163", "d" + NotJson)]    // a later d does not take it back
    [InlineData("83 a164 c400 01 02 a3636d64 a163", "d" + NotJson)]      // the first problem is the one told
    public void MessagePack_that_JSON_has_no_form_for_is_told_with_the_command(string hex, string bad)
    {
        string read = Read(Hex(hex), WireFormat.MessagePack)!;

        Assert.StartsWith("cmd=c ", read);
        Assert.EndsWith("bad=" + bad, read);
    }

    [Theory]
    [InlineData("c1")]
    [InlineData("81")]
    [InlineData("81 a3636d64")]
    [InlineData("81 a3636d64 a263")]                // a string that is cut
    [InlineData("80 c0")]                           // something behind the map
    [InlineData("81 a3636d64 a163 00")]
    [InlineData("df ffffffff a3636d64 a163")]       // more entries than bytes
    [InlineData("81 a3636d64 a1ff")]                // not UTF-8
    [InlineData("82 a3636d64 a163 a1ff c0")]
    [InlineData("82 a3636d64 a163 a164 a1ff")]
    [InlineData("82 a3636d64 a163 a178 a1ff")]
    [InlineData("82 a3636d64 a163 a164 c1")]
    [InlineData("82 a3636d64 a163 a164 92 01")]
    [InlineData("7b 22636d64223a2263227d")]         // JSON
    public void MessagePack_that_is_cut_or_invalid_is_malformed(string hex) =>
        Assert.Null(Read(Hex(hex), WireFormat.MessagePack));

    [Theory]
    [InlineData("d")]
    [InlineData("options")]
    [InlineData("data")]
    public void A_payload_is_held_to_the_limit_by_its_bytes_as_JSON(string field)
    {
        // Two quotes: a text of the limit less two is just within it.
        string fits = $$"""{"{{field}}":"{{new string('x', Limit - 2)}}","cmd":"c"}""";
        string over = $$"""{"{{field}}":"{{new string('x', Limit - 1)}}","cmd":"c"}""";

        // 11 bytes in MessagePack and 67 in JSON.
        string grows = $$"""{"{{field}}":[{{string.Join(',', Enumerable.Repeat("false", 11))}}],"cmd":"c"}""";

        Assert.DoesNotContain("bad=", Read(MessagePackSample.FromJson(fits), WireFormat.MessagePack));
        Assert.Equal("cmd=c bad=" + field + TooLarge, Read(MessagePackSample.FromJson(over), WireFormat.MessagePack));
        Assert.Equal("cmd=c bad=" + field + TooLarge, Read(MessagePackSample.FromJson(grows), WireFormat.MessagePack));
    }

    [Fact]
    public void A_payload_may_have_as_many_levels_as_in_JSON_and_no_more()
    {
        // JSON takes 64 levels, and the envelope is one of them. The limit is no matter here: 126 bytes are over it.
        static byte[] Nested(int levels) => [0x81, 0xa1, (byte)'d', .. Enumerable.Repeat((byte)0x91, levels - 1), 0x90];
        static string NestedJson(int levels) => $$"""{"d":{{new string('[', levels)}}{{new string(']', levels)}}}""";

        Assert.True(ClientMessage.TryParse(Encoding.UTF8.GetBytes(NestedJson(63)), WireFormat.Json, 1024, out _));
        Assert.True(ClientMessage.TryParse(Nested(63), WireFormat.MessagePack, 1024, out ClientMessage message));
        Assert.Null(message.BadData);
        Assert.Equal(126, message.Data!.Length);

        Assert.False(ClientMessage.TryParse(Encoding.UTF8.GetBytes(NestedJson(64)), WireFormat.Json, 1024, out _));
        Assert.True(ClientMessage.TryParse(Nested(64), WireFormat.MessagePack, 1024, out message));
        Assert.Equal("d" + NotJson, message.BadData);
    }

    /// <summary>
    /// Neither reader throws, whatever arrives, and the quick look for the command to answer agrees with the full
    /// reading; <see cref="Read"/> asserts both.
    /// </summary>
    [Theory]
    [InlineData(WireFormat.Json)]
    [InlineData(WireFormat.MessagePack)]
    internal void Damaged_messages_never_throw_and_both_readings_agree(WireFormat format)
    {
        Random random = new(51);
        string[] names = ["cmd", "ri", "se", "seq", "noreply", "create", "h", "before", "limit", "d", "options", "data", "x"];
        int readable = 0;
        for (int i = 0; i < 20_000; i++)
        {
            IEnumerable<string> fields = Enumerable.Range(0, random.Next(1, 5)).Select(_ =>
                $"\"{names[random.Next(names.Length)]}\":{(random.Next(2) == 0 ? "\"c\\u00e9\"" : MessagePackSample.RandomJson(random))}");
            string json = "{" + string.Join(',', fields) + "}";
            byte[] payload = format == WireFormat.Json ? Encoding.UTF8.GetBytes(json) : MessagePackSample.FromJson(json);
            for (int changes = random.Next(3); changes > 0; changes--)
            {
                payload[random.Next(payload.Length)] = (byte)random.Next(256);
            }

            if (random.Next(10) == 0)
            {
                payload = payload[..random.Next(payload.Length)];
            }

            readable += Read(payload, format) is null ? 0 : 1;
        }

        Assert.InRange(readable, 5_000, 19_000);
    }

    /// <summary>What the room gets from MessagePack is the JSON the client could have sent instead.</summary>
    [Fact]
    public void A_payload_reaches_the_room_as_equal_JSON()
    {
        Random random = new(7);
        for (int i = 0; i < 500; i++)
        {
            string payload = MessagePackSample.RandomJson(random);
            Assert.True(ClientMessage.TryParse(MessagePackSample.FromJson($$"""{"d":{{payload}}}"""), WireFormat.MessagePack, int.MaxValue, out ClientMessage message));
            MessagePackSample.AssertSame(payload, message.Data is null ? "null" : Encoding.UTF8.GetString(message.Data));
        }
    }
}
