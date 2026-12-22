using System.Text;
using System.Text.Json;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using ClientMessagePackToJson = GrainWire.Client.Internal.MessagePackToJson;
using ClientPooledBytes = GrainWire.Client.Internal.PooledBytes;
using ClientConversion = GrainWire.Client.Internal.MessagePackConversion;
using Reference = MessagePack.MessagePackSerializer;

namespace GrainWire.Tests;

/// <summary>The codec against the files of docs/protocol-golden/msgpack, which the TypeScript tests read too.</summary>
public sealed class MessagePackGoldenTests
{
    private static readonly string s_directory = Path.Combine(AppContext.BaseDirectory, "golden");

    public static TheoryData<string> Messages =>
        [.. Directory.GetFiles(s_directory, "*.json").Select(path => Path.GetFileNameWithoutExtension(path)).Order()];

    private static byte[] Hex(string name) =>
        Convert.FromHexString(File.ReadAllText(Path.Combine(s_directory, "msgpack", name + ".hex")).TrimEnd('\n'));

    private static string Json(string name) => File.ReadAllText(Path.Combine(s_directory, name + ".json")).Trim();

    private static List<JsonElement> Entries(string name)
    {
        using JsonDocument document = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(s_directory, "msgpack", name)), new JsonDocumentOptions { MaxDepth = 512 });
        return [.. document.RootElement.Clone().EnumerateArray()];
    }

    private static string Text(JsonElement entry) =>
        entry.TryGetProperty("jsonText", out JsonElement text) ? text.GetString()! : entry.GetProperty("json").GetRawText();

    [Fact]
    public void Every_example_message_has_its_bytes()
    {
        Assert.Equal(18, Messages.Count);
        Assert.Equal(
            Directory.GetFiles(s_directory, "*.json").Select(path => Path.GetFileNameWithoutExtension(path)).Order(),
            Directory.GetFiles(Path.Combine(s_directory, "msgpack"), "*.hex").Select(path => Path.GetFileNameWithoutExtension(path)).Order());
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void An_example_message_converts_to_its_bytes_and_back_to_its_text(string name)
    {
        Assert.Equal(Convert.ToHexStringLower(Hex(name)), Convert.ToHexStringLower(MessagePackSample.FromJson(Json(name))));
        Assert.Equal(Json(name), MessagePackSample.ToJson(Hex(name)));
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void MessagePack_CSharp_reads_and_writes_the_same_bytes(string name)
    {
        Assert.Equal(Json(name), Reference.ConvertToJson(Hex(name)));
        Assert.Equal(Convert.ToHexStringLower(Hex(name)), Convert.ToHexStringLower(Reference.ConvertFromJson(Json(name))));
    }

    [Fact]
    public void Every_example_value_converts_to_its_JSON()
    {
        foreach (JsonElement entry in Entries("values.json"))
        {
            MessagePackSample.AssertSame(
                Text(entry), MessagePackSample.ToJson(Convert.FromHexString(entry.GetProperty("msgpack").GetString()!)));
        }
    }

    [Fact]
    public void Every_canonical_example_value_converts_to_exactly_its_bytes()
    {
        foreach (JsonElement entry in Entries("values.json").Where(entry => entry.GetProperty("canonical").GetBoolean()))
        {
            string actual = Convert.ToHexStringLower(MessagePackSample.FromJson(Text(entry)));
            Assert.True(entry.GetProperty("msgpack").GetString() == actual, $"{entry.GetProperty("note")}: {actual}");
        }
    }

    [Fact]
    public void Every_example_of_what_is_refused_is_refused_for_its_reason()
    {
        foreach (JsonElement entry in Entries("refused.json"))
        {
            byte[] bytes = Convert.FromHexString(entry.GetProperty("msgpack").GetString()!);
            bool malformed = entry.GetProperty("why").GetString() == "malformed";
            MessagePackConversion expected = malformed ? MessagePackConversion.Malformed : MessagePackConversion.NotJson;
            MessagePackConversion actual = MessagePackSample.Convert(bytes, out _, out _);
            Assert.True(expected == actual, $"{entry.GetProperty("note")}: {actual}");

            // What JSON has no form for can still be passed over, to read what comes after it.
            Assert.Equal(!malformed, MessagePackReader.TrySkip(bytes, out int consumed));
            Assert.Equal(malformed ? 0 : bytes.Length, consumed);
        }
    }

    [Fact]
    public void The_client_has_the_codec_too()
    {
        byte[] expected = Hex("snapshot-missed");
        Assert.Equal(expected, GrainWire.Client.Internal.JsonToMessagePack.Convert(Encoding.UTF8.GetBytes(Json("snapshot-missed"))));
        ClientPooledBytes output = default;
        try
        {
            Assert.Equal(ClientConversion.Ok, ClientMessagePackToJson.TryConvert(expected, ref output, int.MaxValue, out _));
            Assert.Equal(Json("snapshot-missed"), Encoding.UTF8.GetString(output.WrittenSpan));
        }
        finally
        {
            output.Dispose();
        }
    }
}
