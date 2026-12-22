using System.Text;
using System.Text.Unicode;

namespace GrainWire.Server.Internal;

/// <content>
/// The MessagePack reader. It reads the envelope where it lies: no document, and no copy but the strings and payloads
/// the message keeps. Each field follows the rule of the JSON reader, with <c>nil</c> for <c>null</c>.
/// </content>
internal sealed partial class ClientMessage
{
    // The envelope is one of the levels that a JSON message may have, so its payloads have one fewer.
    private const int MaxPayloadDepth = MessagePackToJson.MaxDepth - 1;

    // No character takes more bytes in UTF-8 for each of its UTF-16 units than this.
    private const int MaxBytesPerCharacter = 3;

    private enum Field : byte
    {
        Unknown,
        CommandId,
        Incarnation,
        Epoch,
        NoReply,
        Create,
        Seq,
        History,
        Before,
        Limit,
        Data,
        Options,
        JoinData,
    }

    private bool TryReadMessagePack(ReadOnlySpan<byte> payload, int maxPayloadBytes)
    {
        PooledBytes json = default;
        try
        {
            MessagePackReader reader = new(payload);
            if (!reader.TryReadMapHeader(out int count))
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                if (!TryReadKey(ref reader, out Field field, out bool isString))
                {
                    return false;
                }

                if (!isString)
                {
                    // Well-formed, and nothing JSON has a form for: the client is told, as for such a key in a payload.
                    MarkBad(BadField.Key);
                }

                if (!TryReadField(ref reader, field, ref json, maxPayloadBytes))
                {
                    return false;
                }
            }

            return reader.Remaining.IsEmpty;
        }
        finally
        {
            json.Dispose();
        }
    }

    /// <summary>
    /// Reads the value of a field. <see langword="false"/> means malformed; a value of the wrong kind is passed over and
    /// leaves the field as it is when it is absent.
    /// </summary>
    private bool TryReadField(ref MessagePackReader reader, Field field, ref PooledBytes json, int maxPayloadBytes)
    {
        switch (field)
        {
            case Field.CommandId:
                return TryReadText(ref reader, MaxCommandIdLength, out CommandId);
            case Field.Incarnation:
                return TryReadText(ref reader, MaxStreamIdLength, out Incarnation);
            case Field.Epoch:
                return TryReadText(ref reader, MaxStreamIdLength, out Epoch);
            case Field.NoReply:
                return TryReadFlag(ref reader, out NoReply);
            case Field.Create:
                return TryReadFlag(ref reader, out Create);
            case Field.Seq:
                if (reader.TryReadInteger(out Seq))
                {
                    return true;
                }

                Seq = -1;
                return reader.TrySkip();
            case Field.History:
                _history ??= new HistoryNumbers();
                return TryReadWhole(ref reader, 0, long.MaxValue, _history, out _history.Place);
            case Field.Before:
                _history ??= new HistoryNumbers();
                return TryReadWhole(ref reader, 1, long.MaxValue, _history, out _history.Before);
            case Field.Limit:
                _history ??= new HistoryNumbers();
                bool read = TryReadWhole(ref reader, 1, MaxHistoryLimit, _history, out long? limit);
                _history.Limit = (int?)limit;
                return read;
            case Field.Data:
                return TryReadPayload(ref reader, ref json, maxPayloadBytes, BadField.Data, BadField.DataSize, out Data);
            case Field.Options:
                return TryReadPayload(ref reader, ref json, maxPayloadBytes, BadField.Options, BadField.OptionsSize, out Options);
            case Field.JoinData:
                return TryReadPayload(ref reader, ref json, maxPayloadBytes, BadField.JoinData, BadField.JoinDataSize, out JoinData);
            default:
                return reader.TrySkip();
        }
    }

    /// <summary>
    /// Converts a payload to the JSON the room gets, in an array of its own. A payload that JSON has no form for, or
    /// whose JSON is too large, is passed over and marked, so that a <c>cmd</c> behind it is still read.
    /// </summary>
    private bool TryReadPayload(
        ref MessagePackReader reader, ref PooledBytes json, int maxPayloadBytes, BadField notJson, BadField tooLarge, out byte[]? payload)
    {
        payload = null;
        if (reader.TryReadNil())
        {
            return true;
        }

        json.Truncate(0);
        switch (MessagePackToJson.TryConvert(reader.Remaining, ref json, maxPayloadBytes, out int consumed, MaxPayloadDepth))
        {
            case MessagePackConversion.Ok:
                reader.Advance(consumed);
                payload = json.ToArray();
                return true;
            case MessagePackConversion.NotJson:
                MarkBad(notJson);
                return reader.TrySkip();
            case MessagePackConversion.TooLarge:
                MarkBad(tooLarge);
                return reader.TrySkip();
            default:
                return false;
        }
    }

    private void MarkBad(BadField problem)
    {
        if (_badField == BadField.None)
        {
            _badField = problem;
        }
    }

    /// <summary>See <see cref="ReplyTarget"/>. Null for exactly the payloads <see cref="TryReadMessagePack"/> calls malformed, and no others with a command id.</summary>
    private static string? ReplyTargetInMessagePack(ReadOnlySpan<byte> payload)
    {
        MessagePackReader reader = new(payload);
        if (!reader.TryReadMapHeader(out int count))
        {
            return null;
        }

        string? commandId = null;
        bool noReply = false;
        for (int i = 0; i < count; i++)
        {
            if (!TryReadKey(ref reader, out Field field, out _))
            {
                return null;
            }

            bool read = field switch
            {
                Field.CommandId => TryReadText(ref reader, MaxCommandIdLength, out commandId),
                Field.NoReply => TryReadFlag(ref reader, out noReply),
                _ => reader.TrySkip(),
            };
            if (!read)
            {
                return null;
            }
        }

        // Read to the end, so that a payload that is malformed further on gets no reply here either.
        return reader.Remaining.IsEmpty && !noReply ? commandId : null;
    }

    /// <summary>
    /// Reads a key of the envelope. One that is not a string is passed over, whatever it is, and names no field.
    /// <see langword="false"/> means malformed.
    /// </summary>
    private static bool TryReadKey(ref MessagePackReader reader, out Field field, out bool isString)
    {
        field = Field.Unknown;
        isString = reader.PeekKind() == MessagePackKind.String;
        if (!isString)
        {
            return reader.TrySkip();
        }

        if (!reader.TryReadString(out ReadOnlySpan<byte> name) || !Utf8.IsValid(name))
        {
            return false;
        }

        field = FieldOf(name);
        return true;
    }

    private static Field FieldOf(ReadOnlySpan<byte> name) => name switch
    {
        _ when name.SequenceEqual("cmd"u8) => Field.CommandId,
        _ when name.SequenceEqual("d"u8) => Field.Data,
        _ when name.SequenceEqual("ri"u8) => Field.Incarnation,
        _ when name.SequenceEqual("se"u8) => Field.Epoch,
        _ when name.SequenceEqual("seq"u8) => Field.Seq,
        _ when name.SequenceEqual("h"u8) => Field.History,
        _ when name.SequenceEqual("noreply"u8) => Field.NoReply,
        _ when name.SequenceEqual("create"u8) => Field.Create,
        _ when name.SequenceEqual("options"u8) => Field.Options,
        _ when name.SequenceEqual("data"u8) => Field.JoinData,
        _ when name.SequenceEqual("before"u8) => Field.Before,
        _ when name.SequenceEqual("limit"u8) => Field.Limit,
        _ => Field.Unknown,
    };

    /// <summary>Reads a string of 1 to <paramref name="maxLength"/> UTF-16 characters; any other value reads as null.</summary>
    private static bool TryReadText(ref MessagePackReader reader, int maxLength, out string? text)
    {
        text = null;
        if (reader.PeekKind() != MessagePackKind.String)
        {
            return reader.TrySkip();
        }

        if (!reader.TryReadString(out ReadOnlySpan<byte> utf8) || !Utf8.IsValid(utf8))
        {
            return false;
        }

        // The length in bytes settles nearly every case, and no string is made to find out that it is too long.
        if (!utf8.IsEmpty && utf8.Length <= maxLength * MaxBytesPerCharacter && Encoding.UTF8.GetCharCount(utf8) <= maxLength)
        {
            text = Encoding.UTF8.GetString(utf8);
        }

        return true;
    }

    /// <summary>True only for the boolean true; any other value reads as false.</summary>
    private static bool TryReadFlag(ref MessagePackReader reader, out bool flag) =>
        reader.TryReadBoolean(out flag) || reader.TrySkip();

    /// <summary>As <see cref="Whole"/>: nil is absent, and anything else that is not such a number is marked as bad.</summary>
    private static bool TryReadWhole(ref MessagePackReader reader, long min, long max, HistoryNumbers numbers, out long? number)
    {
        number = null;
        if (reader.TryReadNil())
        {
            return true;
        }

        if (!reader.TryReadInteger(out long value))
        {
            // A float, a string, or a uint 64 that no long holds.
            numbers.Bad = true;
            return reader.TrySkip();
        }

        if (value >= min && value <= max)
        {
            number = value;
        }
        else
        {
            numbers.Bad = true;
        }

        return true;
    }
}
