using System.Buffers;
using System.Text.Json;

namespace GrainWire.Bench;

/// <summary>What the benchmark reads of one message in a client's inbox (docs/protocol.md, section 4).</summary>
/// <param name="Type">The message's <c>t</c>.</param>
/// <param name="Room">Its <c>room</c>.</param>
/// <param name="Command">A reply's <c>cmd</c>.</param>
/// <param name="Ok">True when a reply's <c>status</c> is <c>ok</c>.</param>
/// <param name="Ts">The sender's clock in a live "said" event's data; 0 when absent.</param>
/// <param name="Seq">An event's position in the player's stream; 0 when absent.</param>
/// <param name="Epoch">The stream epoch, <c>se</c>.</param>
/// <param name="Ri">The room incarnation, <c>ri</c>.</param>
/// <param name="H">A kept event's history position, or a snapshot's newest one; 0 when absent.</param>
/// <param name="After">A snapshot's <c>after</c>: where its catch-up starts; 0 when absent.</param>
/// <param name="Gap">A snapshot's <c>gap</c>: more was missed than its catch-up carries.</param>
/// <param name="MissedCount">The kept events in a snapshot's catch-up (<c>missed</c>).</param>
/// <param name="MissedH">Their history positions, oldest first.</param>
/// <param name="Mark">The <c>mark</c> in a live "said" event's data; <see langword="null"/> when it has none.</param>
/// <param name="MissedMarks">Every <c>mark</c> in the events of a snapshot's catch-up, oldest first; ordinary events, whose mark is null, add none.</param>
public readonly record struct InboxMessage(
    string? Type,
    string? Room,
    string? Command,
    bool Ok,
    long Ts,
    long Seq,
    string? Epoch,
    string? Ri,
    long H,
    long After,
    bool Gap,
    int MissedCount,
    IReadOnlyList<long> MissedH,
    string? Mark,
    IReadOnlyList<string> MissedMarks)
{
    /// <summary>
    /// Reads a message. The message's own fields are read at the top level only: the events of a catch-up and the
    /// members of a snapshot have fields of the same names.
    /// </summary>
    /// <exception cref="JsonException">The payload is not JSON.</exception>
    public static InboxMessage Parse(ReadOnlySpan<byte> payload)
    {
        Utf8JsonReader reader = new(payload);
        return Parse(ref reader);
    }

    /// <inheritdoc cref="Parse(ReadOnlySpan{byte})"/>
    public static InboxMessage Parse(in ReadOnlySequence<byte> payload)
    {
        Utf8JsonReader reader = new(payload);
        return Parse(ref reader);
    }

    private static InboxMessage Parse(ref Utf8JsonReader reader)
    {
        string? type = null, room = null, command = null, epoch = null, ri = null, mark = null;
        long ts = 0, seq = 0, h = 0, after = 0;
        bool ok = false, gap = false, inMissed = false;
        int missedCount = 0;
        List<long>? missedH = null;
        List<string>? missedMarks = null;
        while (reader.Read())
        {
            if (inMissed)
            {
                if (reader.TokenType == JsonTokenType.EndArray && reader.CurrentDepth == 1)
                {
                    inMissed = false;
                }
                else if (reader.TokenType == JsonTokenType.StartObject && reader.CurrentDepth == 2)
                {
                    missedCount++;
                }
                else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 3 && reader.ValueTextEquals("h"u8))
                {
                    reader.Read();
                    (missedH ??= []).Add(reader.GetInt64());
                }
                else if (reader.TokenType == JsonTokenType.PropertyName && reader.CurrentDepth == 4 && reader.ValueTextEquals("mark"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.String)
                    {
                        (missedMarks ??= []).Add(reader.GetString()!);   // a string token is never null
                    }
                }

                continue;
            }

            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.CurrentDepth == 1)
            {
                if (reader.ValueTextEquals("t"u8)) { reader.Read(); type = reader.GetString(); }
                else if (reader.ValueTextEquals("room"u8)) { reader.Read(); room = reader.GetString(); }
                else if (reader.ValueTextEquals("cmd"u8)) { reader.Read(); command = reader.GetString(); }
                else if (reader.ValueTextEquals("status"u8)) { reader.Read(); ok = reader.ValueTextEquals("ok"u8); }
                else if (reader.ValueTextEquals("seq"u8)) { reader.Read(); seq = reader.GetInt64(); }
                else if (reader.ValueTextEquals("se"u8)) { reader.Read(); epoch = reader.GetString(); }
                else if (reader.ValueTextEquals("ri"u8)) { reader.Read(); ri = reader.GetString(); }
                else if (reader.ValueTextEquals("h"u8)) { reader.Read(); h = reader.GetInt64(); }
                else if (reader.ValueTextEquals("after"u8)) { reader.Read(); after = reader.GetInt64(); }
                else if (reader.ValueTextEquals("gap"u8)) { reader.Read(); gap = reader.TokenType == JsonTokenType.True; }
                else if (reader.ValueTextEquals("missed"u8)) { reader.Read(); inMissed = reader.TokenType == JsonTokenType.StartArray; }
            }
            else if (reader.CurrentDepth == 2 && type is not null && type[0] != '$')
            {
                // An event's data. "t" comes first in every message the gateway writes, so the type is known here.
                if (reader.ValueTextEquals("ts"u8)) { reader.Read(); ts = reader.GetInt64(); }
                else if (reader.ValueTextEquals("mark"u8)) { reader.Read(); mark = reader.TokenType == JsonTokenType.String ? reader.GetString() : null; }
            }
        }

        return new InboxMessage(type, room, command, ok, ts, seq, epoch, ri, h, after, gap, missedCount, missedH ?? [], mark, missedMarks ?? []);
    }
}
