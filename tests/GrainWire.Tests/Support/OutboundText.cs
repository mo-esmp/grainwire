using System.Text;
using GrainWire.Server.Internal;

namespace GrainWire.Tests.Support;

/// <summary>What a gateway sends, as text, for the fault injection that picks a message by what it says.</summary>
internal static class OutboundText
{
    /// <summary>
    /// The JSON of a message in either format. A message is an object, so its first byte tells the formats apart: JSON
    /// begins with a brace, which starts no map in MessagePack.
    /// </summary>
    public static string Of(byte[] payload)
    {
        if (payload is not [not (byte)'{', ..])
        {
            return Encoding.UTF8.GetString(payload);
        }

        PooledBytes json = default;
        try
        {
            MessagePackConversion result = MessagePackToJson.TryConvert(payload, ref json, int.MaxValue, out int consumed);
            return result == MessagePackConversion.Ok && consumed == payload.Length
                ? Encoding.UTF8.GetString(json.WrittenSpan)
                : throw new InvalidOperationException($"The gateway sent MessagePack that is {result}: {Convert.ToHexStringLower(payload)}");
        }
        finally
        {
            json.Dispose();
        }
    }
}
