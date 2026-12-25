using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using GrainWire.Client.Protocol;

namespace GrainWire.Client.Internal;

/// <summary>Reads the messages a gateway sends to an inbox.</summary>
internal static class InboxParser
{
    /// <summary>
    /// Reads one inbox message in a single pass over <paramref name="utf8Json"/>, which the caller may reuse as soon
    /// as this returns: the envelope keeps strings of its own, and of the payload only a copy of <c>d</c>. When a
    /// field appears twice, the last one counts. Returns false, and never throws, for anything that is not a message
    /// this client understands: malformed JSON, not an object, anything but white space after the object, or a field
    /// its type requires is missing.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> utf8Json, [NotNullWhen(true)] out InboxEnvelope? envelope)
    {
        try
        {
            envelope = Parse(utf8Json);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Malformed JSON, or a string that is not valid UTF-8.
            envelope = null;
        }

        return envelope is not null;
    }

    /// <summary>Reads the <c>d</c> of a <c>$presence</c> event.</summary>
    public static PresenceChange? Presence(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && Text(data, "player") is { } player
            ? new PresenceChange(player, Wire.ParseMemberStatus(Text(data, "status")), Text(data, "role"))
            : null;

    private static InboxEnvelope? Parse(ReadOnlySpan<byte> utf8Json)
    {
        Utf8JsonReader reader = new(utf8Json);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            return null;
        }

        // The fields can come in any order, so the type is not known while they are read: all are collected first.
        string? type = null;
        string? room = null;
        string? commandId = null;
        string? code = null;
        string? reason = null;
        string? incarnation = null;
        string? epoch = null;
        long? at = null;
        long? seq = null;
        long? history = null;
        long? after = null;
        long? next = null;
        bool gap = false;
        List<HistoryEvent>? missed = null;
        List<HistoryEvent>? events = null;
        ReplyStatus status = ReplyStatus.Error;
        JsonElement data = default;
        List<Member>? members = null;
        Member? you = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("t"u8))
            {
                type = ReadType(ref reader);
            }
            else if (reader.ValueTextEquals("room"u8))
            {
                room = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("ri"u8))
            {
                incarnation = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("se"u8))
            {
                epoch = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("seq"u8))
            {
                seq = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("d"u8))
            {
                // The element owns a copy of these bytes only, so it stays valid after the payload is gone.
                data = JsonElement.ParseValue(ref reader);
            }
            else if (reader.ValueTextEquals("cmd"u8))
            {
                commandId = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("status"u8))
            {
                status = ReadReplyStatus(ref reader);
            }
            else if (reader.ValueTextEquals("code"u8))
            {
                code = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("reason"u8))
            {
                reason = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("at"u8))
            {
                at = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("members"u8))
            {
                members = ReadMembers(ref reader);
            }
            else if (reader.ValueTextEquals("h"u8))
            {
                history = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("after"u8))
            {
                after = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("next"u8))
            {
                next = ReadNumber(ref reader);
            }
            else if (reader.ValueTextEquals("gap"u8))
            {
                reader.Read();
                gap = reader.TokenType == JsonTokenType.True;
                reader.Skip();
            }
            else if (reader.ValueTextEquals("missed"u8))
            {
                missed = ReadKept(ref reader);
            }
            else if (reader.ValueTextEquals("events"u8))
            {
                events = ReadKept(ref reader);
            }
            else if (reader.ValueTextEquals("you"u8))
            {
                reader.Read();
                you = ReadMember(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        // The object must have ended, and nothing but white space may follow it: the reader throws for anything
        // else, here and for an object that is cut short above. The browser client's JSON.parse refuses the same.
        if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
        {
            return null;
        }

        if (type is null || room is null)
        {
            return null;
        }

        switch (type)
        {
            case Wire.Reply:
                return new ReplyEnvelope
                {
                    Type = type,
                    Room = room,
                    CommandId = commandId,
                    Status = status,
                    Code = code,
                    Reason = reason,
                    Incarnation = incarnation,
                    Epoch = epoch,
                    At = at,
                    Data = data,
                    Events = events,
                    Next = next,
                };

            case Wire.Closed:
                bool hasData = data.ValueKind == JsonValueKind.Object;
                return new ClosedEnvelope
                {
                    Type = type,
                    Room = room,
                    Incarnation = incarnation,
                    Reason = Wire.ParseClosedReason(hasData ? Text(data, "reason") : null),
                    Message = hasData ? Text(data, "message") : null,
                };

            case Wire.Snapshot:
                if (incarnation is null || epoch is null || at is not { } position || you is null)
                {
                    return null;
                }

                return new SnapshotEnvelope
                {
                    Type = type,
                    Room = room,
                    Incarnation = incarnation,
                    Epoch = epoch,
                    At = position,
                    Data = data,
                    Members = members ?? [],
                    You = you,
                    History = history,
                    After = after,
                    Missed = missed ?? [],
                    Gap = gap,
                    Size = utf8Json.Length,
                };

            default:
                if (incarnation is null || epoch is null || seq is not { } sequence)
                {
                    return null;
                }

                return new EventEnvelope
                {
                    Type = type,
                    Room = room,
                    Incarnation = incarnation,
                    Epoch = epoch,
                    Seq = sequence,
                    Data = data,
                    History = history,
                    Size = utf8Json.Length,
                };
        }
    }

    // The Read... helpers below expect the reader on a property name, unless they say otherwise, and leave it on the
    // last token of that property's value, whatever the value is.

    /// <summary>The value when it is a string, otherwise null.</summary>
    private static string? ReadText(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType == JsonTokenType.String)
        {
            return reader.GetString();
        }

        reader.Skip();
        return null;
    }

    /// <summary>Like <see cref="ReadText"/>, without a new string for the framework's own types.</summary>
    private static string? ReadType(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return null;
        }

        if (reader.ValueTextEquals("$reply"u8))
        {
            return Wire.Reply;
        }

        if (reader.ValueTextEquals("$presence"u8))
        {
            return Wire.Presence;
        }

        if (reader.ValueTextEquals("$snapshot"u8))
        {
            return Wire.Snapshot;
        }

        return reader.ValueTextEquals("$closed"u8) ? Wire.Closed : reader.GetString();
    }

    /// <summary>The value when it is a whole number that fits a <see cref="long"/>, otherwise null.</summary>
    private static long? ReadNumber(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType == JsonTokenType.Number)
        {
            return reader.TryGetInt64(out long number) ? number : null;
        }

        reader.Skip();
        return null;
    }

    /// <summary>A reply's status. Anything but "ok" and "rejected" is an error, and so is a value that is not a string.</summary>
    private static ReplyStatus ReadReplyStatus(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return ReplyStatus.Error;
        }

        if (reader.ValueTextEquals("ok"u8))
        {
            return ReplyStatus.Ok;
        }

        return reader.ValueTextEquals("rejected"u8) ? ReplyStatus.Rejected : ReplyStatus.Error;
    }

    /// <summary>
    /// Kept events (a snapshot's <c>missed</c>, a reply's <c>events</c>), without the entries that have no name or no
    /// history position. Null when the value is not an array.
    /// </summary>
    private static List<HistoryEvent>? ReadKept(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        List<HistoryEvent> kept = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                reader.Skip();
                continue;
            }

            string? name = null;
            long? position = null;
            JsonElement data = default;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("t"u8))
                {
                    name = ReadText(ref reader);
                }
                else if (reader.ValueTextEquals("h"u8))
                {
                    position = ReadNumber(ref reader);
                }
                else if (reader.ValueTextEquals("d"u8))
                {
                    data = JsonElement.ParseValue(ref reader);
                }
                else
                {
                    reader.Skip();
                }
            }

            if (name is not null && position is { } h)
            {
                kept.Add(new HistoryEvent(name, h, data));
            }
        }

        return kept;
    }

    /// <summary>A snapshot's members, without the entries that are not members. Null when the value is not an array.</summary>
    private static List<Member>? ReadMembers(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return null;
        }

        List<Member> members = [];
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (ReadMember(ref reader) is { } member)
            {
                members.Add(member);
            }
        }

        return members;
    }

    /// <summary>
    /// One member. Expects the reader on the first token of the value, not on a property name. Null when the value is
    /// not an object with a player.
    /// </summary>
    private static Member? ReadMember(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return null;
        }

        string? player = null;
        string? role = null;
        MemberStatus status = MemberStatus.Online;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("player"u8))
            {
                player = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("role"u8))
            {
                role = ReadText(ref reader);
            }
            else if (reader.ValueTextEquals("status"u8))
            {
                status = ReadMemberStatus(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        return player is null ? null : new Member(player, role, status);
    }

    /// <summary>A member's status, read as <see cref="Wire.ParseMemberStatus"/> reads it: anything but "reconnecting" and "left" is online.</summary>
    private static MemberStatus ReadMemberStatus(ref Utf8JsonReader reader)
    {
        reader.Read();
        if (reader.TokenType != JsonTokenType.String)
        {
            reader.Skip();
            return MemberStatus.Online;
        }

        if (reader.ValueTextEquals("reconnecting"u8))
        {
            return MemberStatus.Reconnecting;
        }

        return reader.ValueTextEquals("left"u8) ? MemberStatus.Left : MemberStatus.Online;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
