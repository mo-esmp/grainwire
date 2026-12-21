using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Unicode;

namespace GrainWire.Rules.Internal;

/// <summary>What an effect does: one method of the room each.</summary>
internal enum RulesEffectKind
{
    Broadcast,
    SendTo,
    SetRole,
    Kick,
    RemoveMember,
    Schedule,
    CancelSchedule,
    Close,
}

/// <summary>
/// One effect of a decision, checked. The strings are copied out of the decision; <see cref="Data"/> points into it,
/// and is good only until the decision is disposed.
/// </summary>
internal readonly struct RulesEffect
{
    public RulesEffectKind Kind { get; init; }

    /// <summary>The event name (<c>broadcast</c>, <c>sendTo</c>) or the deadline name (<c>schedule</c>, <c>cancelSchedule</c>).</summary>
    public string? Name { get; init; }

    /// <summary>The player the effect is about (<c>sendTo</c>, <c>setRole</c>, <c>kick</c>, <c>removeMember</c>).</summary>
    public string? Player { get; init; }

    /// <summary>For <c>broadcast</c>: the player who does not get the event.</summary>
    public string? Except { get; init; }

    /// <summary>For <c>setRole</c>: the new role, null for none.</summary>
    public string? Role { get; init; }

    /// <summary>For <c>kick</c> and <c>close</c>: why.</summary>
    public string? Reason { get; init; }

    /// <summary>For <c>schedule</c>: when.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>For <c>broadcast</c> and <c>sendTo</c>: whether the event joins the room's history.</summary>
    public bool Keep { get; init; }

    /// <summary>The event payload; <see cref="JsonValueKind.Undefined"/> for none.</summary>
    public JsonElement Data { get; init; }
}

/// <summary>
/// A decision of the rules service, read and checked whole: a rejection, or the new state with what to change and
/// send. It owns the pooled buffer the answer was read into; the elements it hands out point into that buffer, so
/// they are good only until <see cref="Dispose"/>.
/// </summary>
internal sealed class RulesDecision : IDisposable
{
    /// <summary>The deadline names that start with this are the bridge's own; a decision may not name one.</summary>
    public const string ReservedPrefix = "$";

    private static readonly string[] s_fields = ["reject", "state", "role", "views", "stateIsPublicView", "clockField", "reply", "effects"];

    private static readonly string[] s_rejectFields = ["reason", "code"];

    private static readonly string[] s_effectFields = ["kind", "name", "player", "except", "role", "reason", "at", "keep", "data"];

    private readonly ArrayPool<byte> _pool;
    private byte[]? _buffer;
    private JsonDocument? _document;

    private RulesDecision(ArrayPool<byte> pool, byte[] buffer, JsonDocument document)
    {
        _pool = pool;
        _buffer = buffer;
        _document = document;
    }

    /// <summary>True when the service refused the input; only <see cref="RejectReason"/> and <see cref="RejectCode"/> count then.</summary>
    public bool IsRejection { get; private set; }

    /// <summary>The reason of a rejection, for the player.</summary>
    public string RejectReason { get; private set; } = "";

    /// <summary>The code of a rejection, or null.</summary>
    public string? RejectCode { get; private set; }

    /// <summary>The new state; never null JSON in a decision that is not a rejection.</summary>
    public JsonElement State { get; private set; }

    /// <summary>For <c>join</c>: the new member's role, or null.</summary>
    public string? Role { get; private set; }

    /// <summary>
    /// True when the decision sets the views: it has <c>views</c>, <c>stateIsPublicView</c> or <c>clockField</c>.
    /// False keeps the views of the previous decision.
    /// </summary>
    public bool SetsViews { get; private set; }

    /// <summary>The <c>views</c> object, or <see cref="JsonValueKind.Undefined"/>.</summary>
    public JsonElement Views { get; private set; }

    /// <summary>Whether the state is the view of everyone without one of their own.</summary>
    public bool StateIsPublicView { get; private set; }

    /// <summary>The top-level field of a view that is set to the room's clock when a snapshot is sent, or null.</summary>
    public string? ClockField { get; private set; }

    /// <summary>For <c>command</c>: what the sender gets back, or <see cref="JsonValueKind.Undefined"/> for nothing.</summary>
    public JsonElement Reply { get; private set; }

    /// <summary>The effects, in order.</summary>
    public RulesEffect[] Effects { get; private set; } = [];

    /// <summary>
    /// Reads a decision and checks all of it. On success the decision owns <paramref name="buffer"/>; on failure the
    /// buffer is returned to the pool here.
    /// </summary>
    /// <param name="pool">The pool <paramref name="buffer"/> came from.</param>
    /// <param name="buffer">The answer, in a rented array.</param>
    /// <param name="length">How many bytes of it are the answer.</param>
    /// <param name="inputKind">The kind of input the decision answers: <c>role</c> is for <c>join</c> only, <c>reply</c> for <c>command</c> only.</param>
    /// <param name="maxStateBytes">The largest state accepted.</param>
    /// <returns>The decision.</returns>
    /// <exception cref="RulesServiceException">The answer is not UTF-8, not JSON or not a valid decision.</exception>
    public static RulesDecision Read(ArrayPool<byte> pool, byte[] buffer, int length, string inputKind, int maxStateBytes)
    {
        // Parse does not look inside strings: it leaves their contents to whoever decodes them. Values are stored, sent
        // back and passed on as the bytes they came as, so the whole answer is checked here, once.
        if (!Utf8.IsValid(buffer.AsSpan(0, length)))
        {
            pool.Return(buffer);
            throw new RulesServiceException("The rules service sent an answer that is not valid UTF-8.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(buffer.AsMemory(0, length));
        }
        catch (JsonException ex)
        {
            pool.Return(buffer);
            throw new RulesServiceException($"The rules service sent an answer that is not JSON: {ex.Message}", ex);
        }

        RulesDecision decision = new(pool, buffer, document);
        try
        {
            decision.Check(document.RootElement, inputKind, maxStateBytes);
            return decision;
        }
        catch (InvalidOperationException ex)
        {
            // A name or a string whose escapes are half of a surrogate pair: valid JSON, but no text.
            decision.Dispose();
            throw Invalid("it has text that is not valid Unicode", ex);
        }
        catch
        {
            decision.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Copies the exact bytes of a value out of the decision: the array that is stored.
    /// </summary>
    /// <param name="element">A value of this decision.</param>
    /// <returns>A new array with the value's UTF-8 JSON.</returns>
    public static byte[] Copy(JsonElement element) => JsonMarshal.GetRawUtf8Value(element).ToArray();

    /// <summary>Releases the parsed document, then returns the buffer to the pool. The elements are no longer good.</summary>
    public void Dispose()
    {
        _document?.Dispose();
        _document = null;
        if (_buffer is { } buffer)
        {
            _buffer = null;
            _pool.Return(buffer);
        }
    }

    private void Check(JsonElement root, string inputKind, int maxStateBytes)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Invalid($"it is {Describe(root.ValueKind)}, not an object");
        }

        JsonElement reject = default;
        JsonElement state = default;
        JsonElement effects = default;
        int seen = 0;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (IsRepeated(s_fields, property.Name, ref seen))
            {
                throw Invalid($"the field '{property.Name}' appears twice");
            }

            JsonElement value = property.Value;
            switch (property.Name)
            {
                case "reject":
                    reject = value;
                    break;
                case "state":
                    state = value;
                    break;
                case "role":
                    Role = OptionalString(value, "role");
                    if (Role is not null && inputKind != "join")
                    {
                        throw Invalid($"it has a role, which only a decision for a join can have, and this is a decision for a {inputKind}");
                    }

                    break;
                case "views":
                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (value.ValueKind != JsonValueKind.Object)
                    {
                        throw Invalid($"views is {Describe(value.ValueKind)}, not an object");
                    }

                    CheckViewers(value);
                    Views = value;
                    SetsViews = true;
                    break;
                case "stateIsPublicView":
                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    {
                        throw Invalid($"stateIsPublicView is {Describe(value.ValueKind)}, not true or false");
                    }

                    StateIsPublicView = value.GetBoolean();
                    SetsViews = true;
                    break;
                case "clockField":
                    ClockField = OptionalString(value, "clockField");
                    if (ClockField is not null)
                    {
                        if (ClockField.Length == 0)
                        {
                            throw Invalid("clockField is empty");
                        }

                        SetsViews = true;
                    }

                    break;
                case "reply":
                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    if (inputKind != "command")
                    {
                        throw Invalid($"it has a reply, which only a decision for a command can have, and this is a decision for a {inputKind}");
                    }

                    Reply = value;
                    break;
                case "effects":
                    effects = value;
                    break;
                default:
                    throw Invalid($"it has the field '{property.Name}', which version {RulesRequest.Version} of the contract does not have");
            }
        }

        if (reject.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            CheckRejection(reject);
        }
        else if (state.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            // A decision with no state would be stored as "no state", and the next request would ask the service to
            // start again: a malformed answer must not silently reset the room.
            throw Invalid("it has no state; a decision that is not a rejection must have one, and null is not one");
        }
        else
        {
            int size = JsonMarshal.GetRawUtf8Value(state).Length;
            if (size > maxStateBytes)
            {
                throw Invalid($"its state is {size} bytes, over MaxStateBytes ({maxStateBytes})");
            }

            State = state;
        }

        if (effects.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            Effects = CheckEffects(effects);
        }
    }

    /// <summary>
    /// Whether an object has had this field before: a field given twice would leave it to the reader which one counts.
    /// </summary>
    /// <param name="fields">The fields the object can have, 32 at most. One it cannot have is refused by its own check.</param>
    /// <param name="name">The field.</param>
    /// <param name="seen">The fields the object has had, one bit for each of <paramref name="fields"/>.</param>
    private static bool IsRepeated(string[] fields, string name, ref int seen)
    {
        int field = Array.IndexOf(fields, name);
        if (field < 0)
        {
            return false;
        }

        int bit = 1 << field;
        bool repeated = (seen & bit) != 0;
        seen |= bit;
        return repeated;
    }

    private static void CheckViewers(JsonElement views)
    {
        HashSet<string> viewers = new(StringComparer.Ordinal);
        foreach (JsonProperty view in views.EnumerateObject())
        {
            if (!viewers.Add(view.Name))
            {
                throw Invalid($"views has the player '{view.Name}' twice");
            }
        }
    }

    private void CheckRejection(JsonElement reject)
    {
        if (reject.ValueKind != JsonValueKind.Object)
        {
            throw Invalid($"reject is {Describe(reject.ValueKind)}, not an object");
        }

        string? reason = null;
        int seen = 0;
        foreach (JsonProperty property in reject.EnumerateObject())
        {
            if (IsRepeated(s_rejectFields, property.Name, ref seen))
            {
                throw Invalid($"reject has the field '{property.Name}' twice");
            }

            switch (property.Name)
            {
                case "reason":
                    reason = OptionalString(property.Value, "reject.reason");
                    break;
                case "code":
                    RejectCode = OptionalString(property.Value, "reject.code");
                    break;
                default:
                    throw Invalid($"reject has the field '{property.Name}', which version {RulesRequest.Version} of the contract does not have");
            }
        }

        RejectReason = reason ?? throw Invalid("reject has no reason");
        IsRejection = true;
    }

    private static RulesEffect[] CheckEffects(JsonElement effects)
    {
        if (effects.ValueKind != JsonValueKind.Array)
        {
            throw Invalid($"effects is {Describe(effects.ValueKind)}, not an array");
        }

        RulesEffect[] checkedEffects = new RulesEffect[effects.GetArrayLength()];
        int index = 0;
        foreach (JsonElement effect in effects.EnumerateArray())
        {
            checkedEffects[index] = CheckEffect(effect, index);
            index++;
        }

        return checkedEffects;
    }

    private static RulesEffect CheckEffect(JsonElement effect, int index)
    {
        string at = $"effects[{index}]";
        if (effect.ValueKind != JsonValueKind.Object)
        {
            throw Invalid($"{at} is {Describe(effect.ValueKind)}, not an object");
        }

        if (!effect.TryGetProperty("kind"u8, out JsonElement kindElement) || kindElement.ValueKind != JsonValueKind.String)
        {
            throw Invalid($"{at} has no kind");
        }

        string kindName = kindElement.GetString()!;
        RulesEffectKind kind = kindName switch
        {
            "broadcast" => RulesEffectKind.Broadcast,
            "sendTo" => RulesEffectKind.SendTo,
            "setRole" => RulesEffectKind.SetRole,
            "kick" => RulesEffectKind.Kick,
            "removeMember" => RulesEffectKind.RemoveMember,
            "schedule" => RulesEffectKind.Schedule,
            "cancelSchedule" => RulesEffectKind.CancelSchedule,
            "close" => RulesEffectKind.Close,
            _ => throw Invalid($"{at} is of the kind '{kindName}', which version {RulesRequest.Version} of the contract does not have"),
        };
        at = $"{at} ({kindName})";

        string? name = null;
        string? player = null;
        string? except = null;
        string? role = null;
        string? reason = null;
        DateTimeOffset? due = null;
        bool keep = false;
        JsonElement data = default;
        int seen = 0;
        foreach (JsonProperty property in effect.EnumerateObject())
        {
            string field = property.Name;
            JsonElement value = property.Value;
            if (IsRepeated(s_effectFields, field, ref seen))
            {
                throw Invalid($"{at} has the field '{field}' twice");
            }

            if (field == "kind")
            {
                continue;
            }

            if (!Allows(kind, field))
            {
                throw Invalid($"{at} has the field '{field}', which this kind of effect does not have");
            }

            switch (field)
            {
                case "name":
                    name = OptionalString(value, $"{at}.name");
                    break;
                case "player":
                    player = OptionalString(value, $"{at}.player");
                    break;
                case "except":
                    except = OptionalString(value, $"{at}.except");
                    break;
                case "role":
                    role = OptionalString(value, $"{at}.role");
                    break;
                case "reason":
                    reason = OptionalString(value, $"{at}.reason");
                    break;
                case "keep":
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        keep = value.GetBoolean();
                    }
                    else if (value.ValueKind != JsonValueKind.Null)
                    {
                        throw Invalid($"{at}.keep is {Describe(value.ValueKind)}, not true or false");
                    }

                    break;
                case "at":
                    if (value.ValueKind == JsonValueKind.Null)
                    {
                        break;
                    }

                    due = Instant(value) ?? throw Invalid($"{at}.at is not an ISO 8601 date and time with an offset");
                    break;
                case "data":
                    if (value.ValueKind != JsonValueKind.Null)
                    {
                        data = value;
                    }

                    break;
            }
        }

        switch (kind)
        {
            case RulesEffectKind.Broadcast:
                Required(name, at, "name");
                break;
            case RulesEffectKind.SendTo:
                Required(player, at, "player");
                Required(name, at, "name");
                break;
            case RulesEffectKind.SetRole or RulesEffectKind.Kick or RulesEffectKind.RemoveMember:
                Required(player, at, "player");
                break;
            case RulesEffectKind.Schedule:
                Deadline(name, at);
                if (due is null)
                {
                    throw Invalid($"{at} has no at");
                }

                break;
            case RulesEffectKind.CancelSchedule:
                Deadline(name, at);
                break;
        }

        return new RulesEffect
        {
            Kind = kind,
            Name = name,
            Player = player,
            Except = except,
            Role = role,
            Reason = reason,
            At = due ?? default,
            Keep = keep,
            Data = data,
        };
    }

    private static bool Allows(RulesEffectKind kind, string field) => kind switch
    {
        RulesEffectKind.Broadcast => field is "name" or "data" or "except" or "keep",
        RulesEffectKind.SendTo => field is "player" or "name" or "data" or "keep",
        RulesEffectKind.SetRole => field is "player" or "role",
        RulesEffectKind.Kick => field is "player" or "reason",
        RulesEffectKind.RemoveMember => field is "player",
        RulesEffectKind.Schedule => field is "name" or "at",
        RulesEffectKind.CancelSchedule => field is "name",
        RulesEffectKind.Close => field is "reason",
        _ => false,
    };

    private static void Required(string? value, string at, string field)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw Invalid($"{at} has no {field}");
        }
    }

    private static void Deadline(string? name, string at)
    {
        Required(name, at, "name");

        // Not null: Required threw otherwise.
        if (name!.StartsWith(ReservedPrefix, StringComparison.Ordinal))
        {
            throw Invalid($"{at} names the deadline '{name}'; names that start with '{ReservedPrefix}' are reserved for the bridge");
        }
    }

    /// <summary>
    /// Reads a date and time that names one instant: with <c>Z</c> or a numeric offset. Without one, it would be read
    /// with the machine's own offset, and be another instant on another silo.
    /// </summary>
    /// <returns>The instant, or null when the value is anything else.</returns>
    private static DateTimeOffset? Instant(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out DateTimeOffset instant))
        {
            return null;
        }

        // Not null: the value is a string. It parsed, so what follows the T is a time and at most one offset; the
        // dashes of the date come before it.
        string text = value.GetString()!;
        int time = text.IndexOf('T', StringComparison.Ordinal);
        return time >= 0 && text.AsSpan(time).ContainsAny('Z', '+', '-') ? instant : null;
    }

    private static string? OptionalString(JsonElement value, string what) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        _ => throw Invalid($"{what} is {Describe(value.ValueKind)}, not a string"),
    };

    private static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Object => "an object",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        _ => "null",
    };

    private static RulesServiceException Invalid(string why, Exception? inner = null) =>
        new($"The rules service sent an invalid decision: {why}.", inner);
}
