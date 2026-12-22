using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GrainWire.Server.Internal;

namespace GrainWire.Tests.Support;

/// <summary>What the tests of the MessagePack codec share: short forms of the conversions, comparing, and random JSON.</summary>
internal static class MessagePackSample
{
    // Characters of one to four bytes in UTF-8, and those JSON escapes.
    private static readonly string[] s_characters =
        ["a", "Z", "0", " ", "\"", "\\", "/", "\n", "\t", "\u0000", "\u001f", "\u007f", "<", "&", "é", "\u2028", "漢", "\ufeff", "😀"];

    private static readonly JsonSerializerOptions s_relaxed =
        new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The integers on both sides of every change of form.</summary>
    public static readonly long[] Boundaries =
    [
        long.MinValue, -2147483649, -2147483648, -32769, -32768, -129, -128, -33, -32, -1,
        0, 127, 128, 255, 256, 65535, 65536, 4294967295, 4294967296, long.MaxValue,
    ];

    public static byte[] FromJson(string json) => JsonToMessagePack.Convert(Encoding.UTF8.GetBytes(json));

    public static string ToJson(ReadOnlySpan<byte> messagePack)
    {
        MessagePackConversion result = Convert(messagePack, out string json, out int consumed);
        Assert.Equal(MessagePackConversion.Ok, result);
        Assert.Equal(messagePack.Length, consumed);
        return json;
    }

    public static MessagePackConversion Convert(
        ReadOnlySpan<byte> messagePack, out string json, out int consumed, int maxOutputBytes = int.MaxValue)
    {
        PooledBytes output = default;
        try
        {
            MessagePackConversion result = MessagePackToJson.TryConvert(messagePack, ref output, maxOutputBytes, out consumed);
            json = Encoding.UTF8.GetString(output.WrittenSpan);
            if (result != MessagePackConversion.Ok)
            {
                Assert.Equal("", json);
                Assert.Equal(0, consumed);
            }

            return result;
        }
        finally
        {
            output.Dispose();
        }
    }

    public static void AssertSame(string expected, string actual)
    {
        JsonDocumentOptions options = new() { MaxDepth = 512 };
        using JsonDocument left = JsonDocument.Parse(expected, options);
        using JsonDocument right = JsonDocument.Parse(actual, options);
        Assert.True(Same(left.RootElement, right.RootElement), $"Expected: {expected}\nActual:   {actual}");
    }

    /// <summary>
    /// Whether two documents are equal: names in the same order, repeated ones too, and numbers by value, however they
    /// are written.
    /// </summary>
    private static bool Same(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                List<JsonProperty> leftProperties = [.. left.EnumerateObject()];
                List<JsonProperty> rightProperties = [.. right.EnumerateObject()];
                return leftProperties.Count == rightProperties.Count
                    && leftProperties.Zip(rightProperties)
                        .All(pair => pair.First.Name == pair.Second.Name && Same(pair.First.Value, pair.Second.Value));
            case JsonValueKind.Array:
                return left.GetArrayLength() == right.GetArrayLength()
                    && left.EnumerateArray().Zip(right.EnumerateArray()).All(pair => Same(pair.First, pair.Second));
            case JsonValueKind.String:
                return left.GetString() == right.GetString();
            case JsonValueKind.Number:
                // As whole numbers when both are written so: a double would take two large ones for equal.
                return BigInteger.TryParse(left.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out BigInteger a)
                    && BigInteger.TryParse(right.GetRawText(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out BigInteger b)
                        ? a == b
                        : left.GetDouble() == right.GetDouble();
            default:
                return true;
        }
    }

    /// <summary>
    /// A random JSON document. A whole number is never written as a float, so that its MessagePack form can be had
    /// back from the JSON made of it.
    /// </summary>
    public static string RandomJson(Random random)
    {
        StringBuilder json = new();
        AppendValue(json, random, depth: 0);
        return json.ToString();
    }

    private static void AppendValue(StringBuilder json, Random random, int depth)
    {
        switch (random.Next(depth < 5 ? 10 : 7))
        {
            case 0:
                json.Append("null");
                break;
            case 1:
                json.Append(random.Next(2) == 0 ? "true" : "false");
                break;
            case 2:
                json.Append(Boundaries[random.Next(Boundaries.Length)]);
                break;
            case 3:
                // Shifted, so that every length is as likely.
                ulong bits = (ulong)random.NextInt64(long.MinValue, long.MaxValue) >> random.Next(64);
                json.Append(random.Next(2) == 0 ? bits.ToString() : (-(long)(bits >> 1)).ToString());
                break;
            case 4:
                double value = BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue));
                json.Append(double.IsFinite(value) && value != Math.Floor(value) ? value.ToString("R", CultureInfo.InvariantCulture) : "0.25");
                break;
            case 5:
            case 6:
                AppendString(json, random);
                break;
            case 7:
                json.Append('[');
                int elements = random.Next(4) == 0 ? random.Next(12, 20) : random.Next(5);
                for (int i = 0; i < elements; i++)
                {
                    json.Append(i > 0 ? "," : "");
                    AppendValue(json, random, depth + 1);
                }

                json.Append(']');
                break;
            default:
                json.Append('{');
                int entries = random.Next(8) == 0 ? random.Next(12, 20) : random.Next(5);
                for (int i = 0; i < entries; i++)
                {
                    json.Append(i > 0 ? ", " : "");
                    AppendString(json, random);
                    json.Append(": ");
                    AppendValue(json, random, depth + 1);
                }

                json.Append('}');
                break;
        }
    }

    private static void AppendString(StringBuilder json, Random random)
    {
        StringBuilder text = new();
        int length = random.Next(6) == 0 ? random.Next(20, 300) : random.Next(8);
        for (int i = 0; i < length; i++)
        {
            text.Append(s_characters[random.Next(s_characters.Length)]);
        }

        // Escaped as much as JSON allows, or as little.
        json.Append(random.Next(2) == 0
            ? JsonSerializer.Serialize(text.ToString())
            : JsonSerializer.Serialize(text.ToString(), s_relaxed));
    }
}
