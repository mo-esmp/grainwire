using System.Diagnostics.CodeAnalysis;
using GrainWire.Client.Protocol;
using MqttWire;

namespace GrainWire.Client.Internal;

/// <summary>
/// The messages of one connection attempt, on their way to the client. The format belongs to the connection a message
/// arrived on: one that is still being delivered from an old connection is read in the old one's format, whatever the
/// connection that replaces it was granted.
/// </summary>
/// <param name="maxMessageBytes">The largest packet the client accepts.</param>
/// <param name="receive">Handles a message this client understands. It runs on the connection's read loop.</param>
internal sealed class ConnectionInbox(int maxMessageBytes, Action<InboxEnvelope> receive)
{
    // JSON is at most about 6 times as long as the MessagePack it says the same as: "false," for one byte, and six
    // characters for a control character in a string. A message past this bound is no message of a server's, and the
    // bound keeps what a small packet can make this client hold in proportion to the packets it accepts.
    private const int MaxGrowth = 8;

    private readonly int _maxJsonBytes = (int)Math.Min((long)maxMessageBytes * MaxGrowth, int.MaxValue);

    // Written by the thread that connects and read by the connection's read loop.
    private volatile WireFormat _format = WireFormat.Json;

    /// <summary>What CONNACK granted this connection. Set before the inbox is subscribed, so before any message can come.</summary>
    public WireFormat Format
    {
        get => _format;
        set => _format = value;
    }

    /// <summary>MqttWire's message handler. A message this client does not understand is dropped, whatever its format.</summary>
    public void Receive(in MqttPublish message)
    {
        // The payload is valid only during this call, so everything an envelope keeps is copied out of it here.
        if (TryRead(message.Payload, out InboxEnvelope? envelope))
        {
            receive(envelope);
        }
    }

    /// <summary>Reads a message in the connection's format.</summary>
    internal bool TryRead(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out InboxEnvelope? envelope)
    {
        if (_format == WireFormat.Json)
        {
            return InboxEnvelope.TryParse(payload, out envelope);
        }

        // By way of JSON: what the app gets is a JsonElement, whose text has to be made in any case, and one reader
        // of envelopes cannot disagree with itself.
        PooledBytes json = default;
        try
        {
            if (MessagePackToJson.TryConvert(payload, ref json, _maxJsonBytes, out int consumed) == MessagePackConversion.Ok
                && consumed == payload.Length)
            {
                return InboxEnvelope.TryParse(json.WrittenSpan, out envelope);
            }
        }
        finally
        {
            json.Dispose();
        }

        envelope = null;
        return false;
    }
}
