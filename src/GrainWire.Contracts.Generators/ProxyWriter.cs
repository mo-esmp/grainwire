namespace GrainWire.Contracts.Generators;

/// <summary>
/// Writes the members of a room proxy: one method per command, one subscription per event. Each is one call of
/// the room's own method with the contract's name, so a proxy behaves as the room does.
/// </summary>
internal static class ProxyWriter
{
    private const string Room = "global::GrainWire.Client.Room";
    private const string EventMeta = "global::GrainWire.Client.EventMeta";
    private const string Json = "global::System.Text.Json.JsonElement";
    private const string Tail = "global::System.TimeSpan? timeout = null, global::System.Threading.CancellationToken cancellationToken = default";

    /// <summary>
    /// Writes the generated part of the class.
    /// </summary>
    /// <param name="model">The class and its contract.</param>
    /// <returns>The source text.</returns>
    public static string Write(ProxyModel model)
    {
        string name = model.Shell.Name;
        string room = $"{Room}<{model.ViewType}>";
        CodeWriter code = new();
        code.OpenType(model.Shell);

        code.Line($"/// <summary>The room type of <c>{model.Contract}</c>.</summary>");
        code.Line($"public const string RoomType = \"{model.RoomType}\";");
        code.Line();

        code.Line($"/// <summary>Gives a room that was joined the commands and events of <c>{model.Contract}</c>.</summary>");
        code.Line("/// <param name=\"room\">The room. Nothing checks that its type is <see cref=\"RoomType\"/>.</param>");
        code.Line("/// <exception cref=\"global::System.ArgumentNullException\"><paramref name=\"room\"/> is null.</exception>");
        code.Open($"public {name}({room} room)");
        code.Line("global::System.ArgumentNullException.ThrowIfNull(room);");
        code.Line("Room = room;");
        code.Close();
        code.Line();

        code.Line("/// <summary>The room itself: its view, members and snapshots, its presence and closing, its history, and leaving it.</summary>");
        code.Line($"public {room} Room {{ get; }}");
        code.Line();

        code.Line("/// <summary>");
        code.Line("/// Joins the room <paramref name=\"id\"/> of the type <see cref=\"RoomType\"/>, as <c>GrainWireClient.JoinAsync</c>");
        code.Line("/// does, with the same exceptions.");
        code.Line("/// </summary>");
        code.Line("/// <param name=\"client\">The connection.</param>");
        code.Line("/// <param name=\"id\">The room id.</param>");
        code.Line("/// <param name=\"options\">Whether to create the room, and what to send with the join.</param>");
        code.Line("/// <param name=\"cancellationToken\">Stops waiting for the join.</param>");
        code.Line("/// <returns>The room, once its first snapshot has arrived.</returns>");
        code.Open($"public static async global::System.Threading.Tasks.Task<{name}> JoinAsync(global::GrainWire.Client.GrainWireClient client, string id, global::GrainWire.Client.JoinOptions? options = null, global::System.Threading.CancellationToken cancellationToken = default)");
        code.Line("global::System.ArgumentNullException.ThrowIfNull(client);");
        code.Line($"return new {name}(await client.JoinAsync<{model.ViewType}>(RoomType, id, options, cancellationToken).ConfigureAwait(false));");
        code.Close();

        foreach (CommandModel command in model.Commands)
        {
            code.Line();
            WriteCommand(code, command, model.Contract);
        }

        foreach (EventModel @event in model.Events)
        {
            code.Line();
            WriteEvent(code, @event, model.Contract);
        }

        code.CloseType(model.Shell);
        return code.ToString();
    }

    private static void WriteCommand(CodeWriter code, CommandModel command, string contract)
    {
        string parameter = command.PayloadType is null ? "" : $"{command.PayloadType} {command.PayloadName}";
        string argument = command.PayloadType is null ? "null" : command.PayloadName;
        string source = $"<c>{contract}.{command.Method}</c>";
        if (command.Return == CommandReturn.Void)
        {
            code.Line($"/// <summary>Sends the command <c>{command.Name}</c> ({source}) without waiting for a reply, as <c>Room.Send</c> does. Nothing reports whether it was applied.</summary>");
            WritePayloadParameter(code, command);
            code.Line($"public void {command.Method}({parameter}) => Room.Send(\"{command.Name}\", {argument});");
            return;
        }

        string separator = parameter.Length == 0 ? "" : ", ";
        code.Line($"/// <summary>Sends the command <c>{command.Name}</c> ({source}) and waits for its outcome, as <c>Room.RequestAsync</c> does, with the same exceptions.</summary>");
        WritePayloadParameter(code, command);
        code.Line("/// <param name=\"timeout\">How long to wait for a reply. Null: the client's request timeout.</param>");
        code.Line("/// <param name=\"cancellationToken\">Stops waiting and re-sending. A command that was already sent may still be applied.</param>");
        if (command.Return == CommandReturn.TaskOfResult)
        {
            code.Line("/// <returns>What the room's handler returned, once the command has committed.</returns>");
            code.Line($"public global::System.Threading.Tasks.Task<{command.ResultType}> {command.Method}({parameter}{separator}{Tail}) =>");
            code.Line($"    Room.RequestAsync<{command.ResultType}>(\"{command.Name}\", {argument}, timeout, cancellationToken);");
        }
        else
        {
            code.Line("/// <returns>A task that completes once the command has committed.</returns>");
            code.Line($"public global::System.Threading.Tasks.Task {command.Method}({parameter}{separator}{Tail}) =>");
            code.Line($"    Room.RequestAsync(\"{command.Name}\", {argument}, timeout, cancellationToken);");
        }
    }

    private static void WritePayloadParameter(CodeWriter code, CommandModel command)
    {
        if (command.PayloadType is not null)
        {
            // A documentation comment names a parameter by the bare word, also one that is written with an @.
            code.Line($"/// <param name=\"{command.PayloadName.TrimStart('@')}\">The command's payload.</param>");
        }
    }

    private static void WriteEvent(CodeWriter code, EventModel @event, string contract)
    {
        string summary = $"/// <summary>Calls <paramref name=\"handler\"/> for every event <c>{@event.Name}</c> (<c>{contract}.{@event.Method}</c>), in order, as <c>Room.On</c> does. Dispose the result to stop.</summary>";
        const string Parameter = "/// <param name=\"handler\">Called with each event.</param>";
        const string Returns = "/// <returns>The subscription.</returns>";
        if (@event.PayloadType is { } payload)
        {
            code.Line(summary);
            code.Line(Parameter);
            code.Line(Returns);
            code.Line($"public global::System.IDisposable On{@event.Method}(global::System.Action<{payload}> handler) =>");
            code.Line($"    Room.On<{payload}>(\"{@event.Name}\", handler);");
            code.Line();
            code.Line(summary);
            code.Line(Parameter);
            code.Line(Returns);
            code.Line($"public global::System.IDisposable On{@event.Method}(global::System.Action<{payload}, {EventMeta}> handler) =>");
            code.Line($"    Room.On<{payload}>(\"{@event.Name}\", handler);");
            return;
        }

        // An event without data is read as an empty JSON value, which is never looked at.
        code.Line(summary);
        code.Line(Parameter);
        code.Line(Returns);
        code.Open($"public global::System.IDisposable On{@event.Method}(global::System.Action handler)");
        code.Line("global::System.ArgumentNullException.ThrowIfNull(handler);");
        code.Line($"return Room.On<{Json}>(\"{@event.Name}\", ({Json} _, {EventMeta} _) => handler());");
        code.Close();
        code.Line();
        code.Line(summary);
        code.Line(Parameter);
        code.Line(Returns);
        code.Open($"public global::System.IDisposable On{@event.Method}(global::System.Action<{EventMeta}> handler)");
        code.Line("global::System.ArgumentNullException.ThrowIfNull(handler);");
        code.Line($"return Room.On<{Json}>(\"{@event.Name}\", ({Json} _, {EventMeta} meta) => handler(meta));");
        code.Close();
    }
}
