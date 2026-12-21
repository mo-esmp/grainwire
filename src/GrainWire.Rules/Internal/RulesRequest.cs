using System.Buffers;
using System.Text.Json;
using System.Text.Unicode;

namespace GrainWire.Rules.Internal;

/// <summary>
/// One thing that happened in a room, as the rules service is told about it (the request's <c>input</c>).
/// </summary>
/// <param name="Kind"><c>create</c>, <c>join</c>, <c>rejoin</c>, <c>command</c>, <c>deadline</c>, <c>presence</c> or <c>left</c>.</param>
internal readonly record struct RulesInput(string Kind)
{
    /// <summary>The player who did it; null for <c>deadline</c>.</summary>
    public string? Player { get; init; }

    /// <summary>The player's role, or null when they have none or are not a member.</summary>
    public string? Role { get; init; }

    /// <summary>The command name or the deadline name.</summary>
    public string? Name { get; init; }

    /// <summary>
    /// The client's payload exactly as it sent it (JSON, UTF-8): the creation options, the join data or the command
    /// payload. Empty for none.
    /// </summary>
    public ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>For <c>join</c>: whether the player is creating the room.</summary>
    public bool? IsCreator { get; init; }

    /// <summary>For <c>presence</c>: <c>online</c> or <c>reconnecting</c>.</summary>
    public string? Status { get; init; }

    /// <summary>For <c>left</c>: <c>grace-expired</c> or <c>removed</c>.</summary>
    public string? Reason { get; init; }
}

/// <summary>
/// What a room sends for one operation: who it is, its clock, its stored state and what happened.
/// </summary>
/// <param name="RoomType">The room type.</param>
/// <param name="RoomId">The room id.</param>
/// <param name="Now">The room's clock.</param>
/// <param name="State">The stored state (UTF-8 JSON), or null before the service has made one.</param>
/// <param name="Members">The roster, or null to leave it out.</param>
/// <param name="Input">What happened.</param>
internal readonly record struct RulesRequest(
    string RoomType,
    string RoomId,
    DateTimeOffset Now,
    byte[]? State,
    IReadOnlyList<RoomMember>? Members,
    RulesInput Input)
{
    /// <summary>The version of the contract this bridge speaks, the request's first field.</summary>
    public const int Version = 1;

    /// <summary>
    /// A size the request will most likely fit in, so that the buffer it is written into need not grow.
    /// </summary>
    public int EstimatedSize =>
        512 + (State?.Length ?? 0) + Input.Data.Length + (Members?.Count ?? 0) * 96
        + 3 * (RoomType.Length + RoomId.Length + (Input.Player?.Length ?? 0) + (Input.Name?.Length ?? 0) + (Input.Role?.Length ?? 0));

    /// <summary>
    /// Writes the request as JSON: <c>version</c> first, null fields left out, the stored state and the client's
    /// payload copied in as they are.
    /// </summary>
    /// <param name="output">Where the JSON goes.</param>
    /// <exception cref="RulesPayloadException">The client's payload is not valid JSON.</exception>
    public void WriteTo(IBufferWriter<byte> output)
    {
        // The writer's validation below catches a client payload that is not JSON, but not a byte that is not UTF-8
        // inside a string of it: it leaves the contents of strings to whoever decodes them.
        if (!Utf8.IsValid(Input.Data.Span))
        {
            throw new RulesPayloadException();
        }

        // Validation stays on (the default) for the client payload. The stored state was checked when it was stored,
        // so it is written unchecked.
        using Utf8JsonWriter writer = new(output);
        writer.WriteStartObject();
        writer.WriteNumber("version"u8, Version);
        writer.WriteString("roomType"u8, RoomType);
        writer.WriteString("roomId"u8, RoomId);
        writer.WriteString("now"u8, Now);
        if (State is not null)
        {
            writer.WritePropertyName("state"u8);
            writer.WriteRawValue(State, skipInputValidation: true);
        }

        if (Members is not null)
        {
            writer.WriteStartArray("members"u8);
            foreach (RoomMember member in Members)
            {
                writer.WriteStartObject();
                writer.WriteString("player"u8, member.Player.Value);
                if (member.Role is not null)
                {
                    writer.WriteString("role"u8, member.Role);
                }

                writer.WriteString("presence"u8, Presence(member.Presence));
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        writer.WriteStartObject("input"u8);
        writer.WriteString("kind"u8, Input.Kind);
        WriteIfSet(writer, "player"u8, Input.Player);
        WriteIfSet(writer, "role"u8, Input.Role);
        WriteIfSet(writer, "name"u8, Input.Name);
        if (!Input.Data.IsEmpty)
        {
            writer.WritePropertyName("data"u8);
            try
            {
                writer.WriteRawValue(Input.Data.Span);
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                throw new RulesPayloadException(ex);
            }
        }

        if (Input.IsCreator is { } isCreator)
        {
            writer.WriteBoolean("isCreator"u8, isCreator);
        }

        WriteIfSet(writer, "status"u8, Input.Status);
        WriteIfSet(writer, "reason"u8, Input.Reason);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteIfSet(Utf8JsonWriter writer, ReadOnlySpan<byte> name, string? value)
    {
        if (value is not null)
        {
            writer.WriteString(name, value);
        }
    }

    private static string Presence(PresenceStatus status) => status switch
    {
        PresenceStatus.Online => "online",
        PresenceStatus.Reconnecting => "reconnecting",
        _ => "left",
    };
}

/// <summary>
/// The payload a client sent with a request is not valid JSON in UTF-8, so it cannot be passed on. The room rejects the
/// request.
/// </summary>
/// <param name="inner">What the JSON writer said, or null for a payload that is not UTF-8.</param>
internal sealed class RulesPayloadException(Exception? inner = null) : Exception("The payload is not valid JSON.", inner);
