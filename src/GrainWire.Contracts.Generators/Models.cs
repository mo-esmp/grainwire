using Microsoft.CodeAnalysis;

namespace GrainWire.Contracts.Generators;

// What the generator carries from one step to the next. Text only, compared by value: a model that held a symbol
// would keep a whole compilation alive, and would never be equal to the one before, so nothing would be cached.

/// <summary>
/// The partial type the generator adds members to: where it is declared and how.
/// </summary>
/// <param name="Namespace">The namespace, or <see langword="null"/> for the global one.</param>
/// <param name="Declarations">
/// The declarations to open, outermost first, such as <c>partial class Games</c> and <c>partial class ChessRoom</c>.
/// The last one is the type itself.
/// </param>
/// <param name="Name">The name of the type as an identifier, for its constructor.</param>
/// <param name="HintName">A name for the generated file that no other type of the compilation gets.</param>
internal sealed record TypeShell(string? Namespace, EquatableArray<string> Declarations, string Name, string HintName)
{
    /// <summary>
    /// Describes <paramref name="type"/>.
    /// </summary>
    /// <param name="type">The type that has the attribute.</param>
    /// <param name="suffix">The end of the file name, which says what was generated.</param>
    /// <returns>The description.</returns>
    public static TypeShell Of(INamedTypeSymbol type, string suffix)
    {
        List<string> declarations = [];
        for (INamedTypeSymbol? current = type; current is not null; current = current.ContainingType)
        {
            string kind = current switch
            {
                { IsRecord: true, TypeKind: TypeKind.Struct } => "record struct",
                { IsRecord: true } => "record",
                { TypeKind: TypeKind.Struct } => "struct",
                { TypeKind: TypeKind.Interface } => "interface",
                _ => "class",
            };
            string parameters = current.TypeParameters.Length == 0
                ? ""
                : "<" + string.Join(", ", current.TypeParameters.Select(parameter => Names.Identifier(parameter.Name))) + ">";
            declarations.Insert(0, $"partial {kind} {Names.Identifier(current.Name)}{parameters}");
        }

        // The display name tells Room<T> from Room; its characters all fit a file name but the ones replaced here,
        // and the @ it puts before a name that is a keyword.
        string hint = type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat)
            .Replace('<', '{').Replace('>', '}').Replace(", ", ",").Replace("@", "");
        return new TypeShell(
            type.ContainingNamespace is { IsGlobalNamespace: false } found ? found.ToDisplayString(Names.Declared) : null,
            declarations.ToEquatableArray(),
            Names.Identifier(type.Name),
            $"{hint}.{suffix}.g.cs");
    }
}

/// <summary>
/// A command of a contract.
/// </summary>
/// <param name="Name">The name on the wire.</param>
/// <param name="Method">The name of the contract's method, as an identifier: the proxy's method takes it.</param>
/// <param name="PayloadType">The payload type as C#, or <see langword="null"/> for none.</param>
/// <param name="PayloadName">The name of the payload parameter, as an identifier.</param>
/// <param name="Return">How a client sends it.</param>
/// <param name="ResultType">The result type as C#, when the command has one.</param>
internal sealed record CommandModel(
    string Name, string Method, string? PayloadType, string PayloadName, CommandReturn Return, string? ResultType)
{
    /// <summary>
    /// Describes <paramref name="command"/>.
    /// </summary>
    /// <param name="command">The command.</param>
    /// <returns>The description.</returns>
    public static CommandModel Of(ContractMember command)
    {
        // The proxy's method has two parameters of its own after the payload.
        string payloadName = command.Method.Parameters is [IParameterSymbol parameter]
                             && parameter.Name is not ("timeout" or "cancellationToken")
            ? Names.Identifier(parameter.Name)
            : "data";
        return new CommandModel(
            command.Name,
            Names.Identifier(command.Method.Name),
            command.Payload?.ToDisplayString(Names.Qualified),
            payloadName,
            command.Return,
            command.Result?.ToDisplayString(Names.Qualified));
    }
}

/// <summary>
/// An event of a contract.
/// </summary>
/// <param name="Name">The name on the wire.</param>
/// <param name="Method">The name of the contract's method.</param>
/// <param name="PayloadType">The payload type as C#, or <see langword="null"/> for none.</param>
internal sealed record EventModel(string Name, string Method, string? PayloadType)
{
    /// <summary>
    /// Describes <paramref name="event"/>.
    /// </summary>
    /// <param name="event">The event.</param>
    /// <returns>The description.</returns>
    public static EventModel Of(ContractMember @event) =>
        new(@event.Name, @event.Method.Name, @event.Payload?.ToDisplayString(Names.Qualified));
}

/// <summary>
/// A class with <c>[RoomProxy]</c> and the contract it names.
/// </summary>
/// <param name="Shell">The class.</param>
/// <param name="Contract">The name of the contract's interface, for the comments.</param>
/// <param name="RoomType">The room type.</param>
/// <param name="ViewType">The type of the room's view as C#.</param>
/// <param name="Commands">The commands.</param>
/// <param name="Events">The events.</param>
internal sealed record ProxyModel(
    TypeShell Shell, string Contract, string RoomType, string ViewType, EquatableArray<CommandModel> Commands,
    EquatableArray<EventModel> Events)
{
    /// <summary>
    /// Reads the class the attribute is on.
    /// </summary>
    /// <param name="context">The class and its attribute.</param>
    /// <returns>The model, or <see langword="null"/> when nothing can be generated: the analyzer says why.</returns>
    public static ProxyModel? Create(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false, IsRecord: false } type
            || context.Attributes is not [{ ConstructorArguments: [{ Value: ITypeSymbol named }] }]
            || Generators.Contract.Read(named) is not { IsUsable: true } contract)
        {
            return null;
        }

        return new ProxyModel(
            TypeShell.Of(type, "RoomProxy"),
            contract.DisplayName,
            contract.RoomType,
            contract.View?.ToDisplayString(Names.Qualified) ?? "global::System.Text.Json.JsonElement",
            contract.Commands.Select(CommandModel.Of).ToEquatableArray(),
            contract.Events.Select(EventModel.Of).ToEquatableArray());
    }
}

/// <summary>
/// A room with <c>[ImplementsContract]</c> and the events of the contract it names.
/// </summary>
/// <param name="Shell">The room class.</param>
/// <param name="Contract">The name of the contract's interface, for the comments.</param>
/// <param name="IsSealed">Whether the room is sealed: a sealed class cannot declare a protected member.</param>
/// <param name="Events">The events.</param>
internal sealed record SenderModel(TypeShell Shell, string Contract, bool IsSealed, EquatableArray<EventModel> Events)
{
    /// <summary>
    /// Reads the room the attribute is on.
    /// </summary>
    /// <param name="context">The room class and its attribute.</param>
    /// <returns>The model, or <see langword="null"/> when nothing can be generated: the analyzer says why.</returns>
    public static SenderModel? Create(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol { TypeKind: TypeKind.Class, IsStatic: false } type
            || !type.DerivesFromRoomGrain()
            || context.Attributes is not [{ ConstructorArguments: [{ Value: ITypeSymbol named }] }]
            || Generators.Contract.Read(named) is not { IsUsable: true } contract)
        {
            return null;
        }

        return new SenderModel(
            TypeShell.Of(type, "RoomEvents"),
            contract.DisplayName,
            type.IsSealed,
            contract.Events.Select(EventModel.Of).ToEquatableArray());
    }
}
