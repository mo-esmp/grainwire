using System.Text;
using GrainWire.Internal;
using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// A parsed client-to-server topic: <c>rooms/{type}/{id}/cmd|sys/{name}</c>, or <c>rooms/$user/me/sys/{name}</c> for
/// the connection's user channel, which takes no commands.
/// </summary>
internal readonly record struct ClientTopic(RoomAddress Room, TopicKind Kind, string Name)
{
    private const int MaxSegmentLength = 128;

    // The user channel as a client names it. The gateway maps it to the connection's own channel.
    private static readonly RoomAddress s_userChannel = new(UserChannel.RoomType, UserChannel.WireId);

    /// <summary>True when the topic names the connection's user channel (<c>$user/me</c>).</summary>
    public bool IsUserChannel => Room.Type is UserChannel.RoomType;

    /// <summary>
    /// Parses a topic from its UTF-8 bytes, as they arrive in a PUBLISH. A topic that is refused allocates nothing;
    /// one that is accepted allocates the strings it keeps.
    /// </summary>
    /// <param name="topic">The topic's UTF-8 bytes.</param>
    /// <param name="result">The parsed topic when the result is true.</param>
    /// <returns>True when the topic is a room command or system topic whose segments are all valid.</returns>
    public static bool TryParse(ReadOnlySpan<byte> topic, out ClientTopic result)
    {
        result = default;
        if (!TryTakeSegment(ref topic, out ReadOnlySpan<byte> prefix, last: false) || !prefix.SequenceEqual("rooms"u8)
            || !TryTakeSegment(ref topic, out ReadOnlySpan<byte> type, last: false)
            || !TryTakeSegment(ref topic, out ReadOnlySpan<byte> id, last: false)
            || !TryTakeSegment(ref topic, out ReadOnlySpan<byte> kindName, last: false)
            || !TryTakeSegment(ref topic, out ReadOnlySpan<byte> name, last: true))
        {
            return false;
        }

        TopicKind kind;
        if (kindName.SequenceEqual("cmd"u8))
        {
            kind = TopicKind.Command;
        }
        else if (kindName.SequenceEqual("sys"u8))
        {
            kind = TopicKind.System;
        }
        else
        {
            return false;
        }

        if (!IsValidSegment(name))
        {
            return false;
        }

        if (!IsValidSegment(type) || !IsValidSegment(id))
        {
            // Looked at only here, so that a room's topic takes the same path as before there was a user channel. The
            // channel takes framework requests only.
            if (kind != TopicKind.System || !type.SequenceEqual("$user"u8) || !id.SequenceEqual("me"u8))
            {
                return false;
            }

            result = new ClientTopic(s_userChannel, kind, NameOf(kind, name));
            return true;
        }

        // The segments are ASCII (IsValidSegment), so one byte is one character.
        result = new ClientTopic(new RoomAddress(Encoding.ASCII.GetString(type), Encoding.ASCII.GetString(id)), kind, NameOf(kind, name));
        return true;
    }

    /// <summary>Takes the bytes up to the next '/'. The last segment must be the rest and hold no '/'.</summary>
    private static bool TryTakeSegment(ref ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> segment, bool last)
    {
        int slash = rest.IndexOf((byte)'/');
        if (last)
        {
            segment = rest;
            return slash < 0;
        }

        if (slash < 0)
        {
            segment = default;
            return false;
        }

        segment = rest[..slash];
        rest = rest[(slash + 1)..];
        return true;
    }

    /// <summary>The same rule as <see cref="RoomAddress.IsValidSegment"/>, on UTF-8 bytes.</summary>
    private static bool IsValidSegment(ReadOnlySpan<byte> segment)
    {
        if (segment.Length is 0 or > MaxSegmentLength)
        {
            return false;
        }

        foreach (byte b in segment)
        {
            if (!(char.IsAsciiLetterOrDigit((char)b) || b is (byte)'_' or (byte)'.' or (byte)'~' or (byte)'-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The system commands every client sends are constants; any other name is a new string.</summary>
    private static string NameOf(TopicKind kind, ReadOnlySpan<byte> name)
    {
        if (kind == TopicKind.System)
        {
            if (name.SequenceEqual("join"u8))
            {
                return Wire.Sys.Join;
            }

            if (name.SequenceEqual("sync"u8))
            {
                return Wire.Sys.Sync;
            }

            if (name.SequenceEqual("leave"u8))
            {
                return Wire.Sys.Leave;
            }

            if (name.SequenceEqual("history"u8))
            {
                return Wire.Sys.History;
            }
        }

        return Encoding.ASCII.GetString(name);
    }
}
