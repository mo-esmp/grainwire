using System.Buffers;
using System.Text.Json;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>Builds the JSON envelopes the gateway sends to a client's inbox. See docs/protocol.md.</summary>
internal static class Envelopes
{
    /// <summary>
    /// A reply. <paramref name="maxBytes"/> is the most bytes the connection takes in one message: a page of history
    /// that is larger loses its oldest events until it fits, and its <c>next</c> then names the first event it still
    /// holds, so the client asks for the rest with its next request. Without this a page that is too large would end
    /// the connection, and the request, sent again after the reconnect, would end the next one.
    /// </summary>
    public static byte[] Reply(string room, string? commandId, RoomReply reply, int maxBytes = int.MaxValue)
    {
        byte[] full = RenderReply(room, commandId, reply, skip: 0);
        if (full.Length <= maxBytes || reply.Events is not { Count: > 0 } events)
        {
            return full;
        }

        int skip = LeaveOut(events, full.Length - maxBytes);
        byte[] trimmed = RenderReply(room, commandId, reply, skip);
        while (trimmed.Length > maxBytes && skip < events.Count)
        {
            trimmed = RenderReply(room, commandId, reply, ++skip);
        }

        return trimmed;
    }

    /// <summary>Renders a reply, leaving out the <paramref name="skip"/> oldest events of a page of history.</summary>
    private static byte[] RenderReply(string room, string? commandId, RoomReply reply, int skip)
    {
        ArrayBufferWriter<byte> buffer = new(256 + Size(reply.Events));
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", Wire.Types.Reply);
            writer.WriteString("room", UserChannel.WireName(room));
            if (commandId is not null)
            {
                writer.WriteString("cmd", commandId);
            }

            writer.WriteString("status", reply.Status switch
            {
                ReplyStatus.Ok => Wire.Status.Ok,
                ReplyStatus.Rejected => Wire.Status.Rejected,
                _ => Wire.Status.Error,
            });
            if (reply.Code is not null)
            {
                writer.WriteString("code", reply.Code);
            }

            if (reply.Reason is not null)
            {
                writer.WriteString("reason", reply.Reason);
            }

            if (reply.Incarnation is not null)
            {
                writer.WriteString("ri", reply.Incarnation);
            }

            // Which snapshot went out just before this reply. The snapshot can be lost on the way while the reply
            // arrives, so the client must be able to tell it from another snapshot that turns up in between.
            if (reply.Snapshot is not null)
            {
                writer.WriteString("se", reply.Snapshot.Epoch);
                writer.WriteNumber("at", reply.Snapshot.At);
            }

            if (reply.Data is { Length: > 0 })
            {
                writer.WritePropertyName("d");
                writer.WriteRawValue(reply.Data, skipInputValidation: true);
            }

            // A page of history. "next" is where the page before this one ends; without it there is none. When
            // events were left out for size, the page before this one ends at the first event that is still here,
            // or, when not even the newest event fits, before that event: the connection can never take it.
            if (reply.Events is { } events)
            {
                WriteKept(writer, "events", events, skip);
                long? next = skip == 0 ? reply.Next : events[Math.Min(skip, events.Count - 1)].History;
                if (next is { } position)
                {
                    writer.WriteNumber("next", position);
                }
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// A snapshot. <paramref name="maxBytes"/> is the most bytes the connection takes in one message: a snapshot whose
    /// catch-up makes it larger loses the oldest events of the catch-up until it fits, and says so with <c>gap</c>,
    /// so the client pages back to them. A snapshot and a kept event can each fit a connection while the two
    /// together do not; without this the snapshot would end the connection, and the join after the reconnect, from
    /// the same place in history, would end the next one.
    /// </summary>
    public static byte[] Snapshot(string room, SnapshotData snapshot, int maxBytes = int.MaxValue)
    {
        byte[] full = RenderSnapshot(room, snapshot, skip: 0);
        if (full.Length <= maxBytes || snapshot.Missed is not { Count: > 0 } missed)
        {
            return full;
        }

        // The gap flag takes a few bytes of its own once anything is left out.
        int skip = LeaveOut(missed, full.Length - maxBytes + (snapshot.Gap ? 0 : 16));
        byte[] trimmed = RenderSnapshot(room, snapshot, skip);
        while (trimmed.Length > maxBytes && skip < missed.Count)
        {
            trimmed = RenderSnapshot(room, snapshot, ++skip);
        }

        // With nothing of the catch-up left, what remains is the snapshot itself. If that does not fit either, it
        // is sent as it always was, and the connection that cannot take it ends.
        return trimmed;
    }

    /// <summary>Renders a snapshot, leaving out the <paramref name="skip"/> oldest events of its catch-up.</summary>
    private static byte[] RenderSnapshot(string room, SnapshotData snapshot, int skip)
    {
        ArrayBufferWriter<byte> buffer = new(512 + (snapshot.View?.Length ?? 0) + Size(snapshot.Missed));
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", Wire.Types.Snapshot);
            writer.WriteString("room", UserChannel.WireName(room));
            writer.WriteString("ri", snapshot.Incarnation);
            writer.WriteString("se", snapshot.Epoch);
            writer.WriteNumber("at", snapshot.At);

            // Only a room that keeps events names a history position, and only an answer to a client that said
            // where it is carries a catch-up.
            if (snapshot.History > 0)
            {
                writer.WriteNumber("h", snapshot.History);
            }

            if (snapshot.After is { } after)
            {
                writer.WriteNumber("after", after);
            }

            if (snapshot.Missed is { Count: > 0 } missed && skip < missed.Count)
            {
                WriteKept(writer, "missed", missed, skip);
            }

            if (snapshot.Gap || skip > 0)
            {
                writer.WriteBoolean("gap", true);
            }

            writer.WritePropertyName("d");
            if (snapshot.View is { Length: > 0 })
            {
                writer.WriteRawValue(snapshot.View, skipInputValidation: true);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteStartArray("members");
            foreach (MemberInfo member in snapshot.Members)
            {
                WriteMember(writer, member);
            }

            writer.WriteEndArray();
            writer.WritePropertyName("you");
            WriteMember(writer, snapshot.You);
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    public static byte[] Closed(string room, string? incarnation, string reason, string? message)
    {
        ArrayBufferWriter<byte> buffer = new(128);
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", Wire.Types.Closed);
            writer.WriteString("room", UserChannel.WireName(room));
            if (!string.IsNullOrEmpty(incarnation))
            {
                writer.WriteString("ri", incarnation);
            }

            writer.WriteStartObject("d");
            writer.WriteString("reason", reason);
            if (message is not null)
            {
                writer.WriteString("message", message);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>An unsequenced notice whose payload the room already serialized (<c>$closed</c>).</summary>
    public static byte[] Notice(DeliveryBatch batch, DeliveryItem item)
    {
        ArrayBufferWriter<byte> buffer = new(128 + (item.Data?.Length ?? 0));
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("t", item.Type);
            writer.WriteString("room", UserChannel.WireName(batch.Room));
            if (!string.IsNullOrEmpty(batch.Incarnation))
            {
                writer.WriteString("ri", batch.Incarnation);
            }

            if (item.Data is { Length: > 0 })
            {
                writer.WritePropertyName("d");
                writer.WriteRawValue(item.Data, skipInputValidation: true);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>
    /// How many of the oldest events to leave out to make a message at least <paramref name="excess"/> bytes
    /// smaller, going by their payloads. An event is a little larger on the wire than its payload, so this can be
    /// one or two short; the caller checks the result and leaves out more.
    /// </summary>
    private static int LeaveOut(List<KeptEvent> events, int excess)
    {
        int skip = 0;
        long saved = 0;
        while (skip < events.Count && saved < excess)
        {
            saved += 16 + (events[skip].Data?.Length ?? 0);
            skip++;
        }

        return skip;
    }

    private static void WriteKept(Utf8JsonWriter writer, string name, List<KeptEvent> events, int skip)
    {
        writer.WriteStartArray(name);
        for (int i = skip; i < events.Count; i++)
        {
            KeptEvent kept = events[i];
            writer.WriteStartObject();
            writer.WriteString("t", kept.Type);
            writer.WriteNumber("h", kept.History);
            if (kept.Data is { Length: > 0 })
            {
                writer.WritePropertyName("d");
                writer.WriteRawValue(kept.Data, skipInputValidation: true);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    /// <summary>About how many bytes a list of kept events takes in an envelope, to size its buffer once.</summary>
    private static int Size(List<KeptEvent>? events)
    {
        if (events is null)
        {
            return 0;
        }

        int size = 0;
        foreach (KeptEvent kept in events)
        {
            size += 48 + (kept.Data?.Length ?? 0);
        }

        return size;
    }

    private static void WriteMember(Utf8JsonWriter writer, MemberInfo member)
    {
        writer.WriteStartObject();
        writer.WriteString("player", member.Player);
        if (member.Role is not null)
        {
            writer.WriteString("role", member.Role);
        }

        writer.WriteString("status", member.Status switch
        {
            PresenceStatus.Online => "online",
            PresenceStatus.Reconnecting => "reconnecting",
            _ => "left",
        });
        writer.WriteEndObject();
    }
}
