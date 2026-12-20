namespace GrainWire.Contracts.Generators;

/// <summary>
/// Writes a room's typed senders: for every event of its contract, a method that broadcasts it and one that sends
/// it to one member. Each is one call of the room's own <c>Broadcast</c> or <c>SendTo</c> with the contract's name.
/// </summary>
internal static class SenderWriter
{
    private const string PlayerId = "global::GrainWire.PlayerId";

    /// <summary>
    /// Writes the generated part of the room class.
    /// </summary>
    /// <param name="model">The room and the events of its contract.</param>
    /// <returns>The source text.</returns>
    public static string Write(SenderModel model)
    {
        // A sealed class cannot declare a protected member; any other room may be derived from.
        string access = model.IsSealed ? "private" : "protected";
        CodeWriter code = new();
        code.OpenType(model.Shell);
        bool first = true;
        foreach (EventModel @event in model.Events)
        {
            if (!first)
            {
                code.Line();
            }

            first = false;
            string source = $"<c>{@event.Name}</c> (<c>{model.Contract}.{@event.Method}</c>)";
            string parameter = @event.PayloadType is null ? "" : $"{@event.PayloadType} data, ";
            string argument = @event.PayloadType is null ? "null" : "data";

            code.Line($"/// <summary>Sends the event {source} to every member once the current command has committed, as <c>Broadcast</c> does.</summary>");
            WriteDataParameter(code, @event);
            code.Line("/// <param name=\"except\">A member who does not get the event, for example the sender.</param>");
            code.Line("/// <param name=\"keep\">True to keep the event in the room's history.</param>");
            code.Line($"{access} void Broadcast{@event.Method}({parameter}{PlayerId}? except = null, bool keep = false) =>");
            code.Line($"    Broadcast(\"{@event.Name}\", {argument}, except, keep);");
            code.Line();
            code.Line($"/// <summary>Sends the event {source} to one member once the current command has committed, as <c>SendTo</c> does.</summary>");
            code.Line("/// <param name=\"player\">The member who gets the event.</param>");
            WriteDataParameter(code, @event);
            code.Line("/// <param name=\"keep\">True to keep the event in the room's history, where only the player can read it.</param>");
            code.Line($"{access} void Send{@event.Method}To({PlayerId} player, {parameter}bool keep = false) =>");
            code.Line($"    SendTo(player, \"{@event.Name}\", {argument}, keep);");
        }

        code.CloseType(model.Shell);
        return code.ToString();
    }

    private static void WriteDataParameter(CodeWriter code, EventModel @event)
    {
        if (@event.PayloadType is not null)
        {
            code.Line("/// <param name=\"data\">The event's payload.</param>");
        }
    }
}
