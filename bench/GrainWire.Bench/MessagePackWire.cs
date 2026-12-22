using System.Buffers;
using System.Reflection;
using GrainWire.Server;
#if MESSAGEPACK
using GrainWire.Server.Internal;
#endif

namespace GrainWire.Bench;

/// <summary>
/// The benchmark's side of a MessagePack connection (docs/protocol.md, section 9). It uses the repository's own codec
/// when this version has one (<see cref="Built"/>), so that the benchmark still builds against versions without it.
/// </summary>
public static class MessagePackWire
{
    /// <summary>The query parameter that asks for a format, and the CONNACK user property that grants it.</summary>
    public const string FormatName = "gw-format";

    /// <summary>Whether this build has the codec.</summary>
    public static bool Built =>
#if MESSAGEPACK
        true;
#else
        false;
#endif

    /// <summary>
    /// The gateway's option that offers MessagePack, or <see langword="null"/> when this version's gateway has none. By
    /// name, so that the benchmark builds without it.
    /// </summary>
    public static PropertyInfo? GatewayOption => typeof(GrainWireGatewayOptions).GetProperty("MessagePack");

    /// <summary>The MessagePack of a JSON message.</summary>
    /// <exception cref="System.Text.Json.JsonException"><paramref name="json"/> is not JSON.</exception>
    /// <exception cref="InvalidOperationException">This build has no codec.</exception>
    public static byte[] FromJson(ReadOnlySpan<byte> json)
    {
#if MESSAGEPACK
        return JsonToMessagePack.Convert(json);
#else
        throw NotBuilt();
#endif
    }

    /// <summary>Reads a message as <see cref="InboxMessage.Parse(in ReadOnlySequence{byte})"/> does, by way of its JSON.</summary>
    /// <exception cref="InvalidDataException">The payload is not one MessagePack value that JSON has a form for.</exception>
    /// <exception cref="InvalidOperationException">This build has no codec.</exception>
    public static InboxMessage Parse(in ReadOnlySequence<byte> payload)
    {
#if MESSAGEPACK
        ReadOnlySpan<byte> bytes = payload.IsSingleSegment ? payload.FirstSpan : payload.ToArray();
        PooledBytes json = new(bytes.Length * 2);
        try
        {
            MessagePackConversion result = MessagePackToJson.TryConvert(bytes, ref json, int.MaxValue, out int consumed);
            return result == MessagePackConversion.Ok && consumed == bytes.Length
                ? InboxMessage.Parse(json.WrittenSpan)
                : throw new InvalidDataException($"A message of {bytes.Length:N0} bytes is not a MessagePack message: {result}, {consumed:N0} bytes read.");
        }
        finally
        {
            json.Dispose();
        }
#else
        throw NotBuilt();
#endif
    }

#if !MESSAGEPACK
    private static InvalidOperationException NotBuilt() => new("This build of the benchmark has no MessagePack (src/Shared/MessagePack).");
#endif
}
