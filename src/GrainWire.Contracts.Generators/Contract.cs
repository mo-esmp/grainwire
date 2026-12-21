using Microsoft.CodeAnalysis;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// How a client sends a command, from the return type of its method.
/// </summary>
internal enum CommandReturn
{
    /// <summary><c>Task</c>: wait for the outcome.</summary>
    Task,

    /// <summary><c>Task&lt;T&gt;</c>: wait for the handler's result.</summary>
    TaskOfResult,

    /// <summary><c>void</c>: send without waiting for a reply.</summary>
    Void,
}

/// <summary>
/// A command or an event of a contract, as the compiler sees it.
/// </summary>
/// <param name="name">The name on the wire.</param>
/// <param name="method">The method that declares it.</param>
internal sealed class ContractMember(string name, IMethodSymbol method)
{
    /// <summary>
    /// The name on the wire.
    /// </summary>
    public string Name { get; } = name;

    /// <summary>
    /// The method that declares it.
    /// </summary>
    public IMethodSymbol Method { get; } = method;

    /// <summary>
    /// The payload type, or <see langword="null"/> when the member carries none.
    /// </summary>
    public ITypeSymbol? Payload => Method.Parameters.Length == 1 ? Method.Parameters[0].Type : null;

    /// <summary>
    /// How a client sends the command. Not used for an event.
    /// </summary>
    public CommandReturn Return { get; init; }

    /// <summary>
    /// The result type of a command that returns <c>Task&lt;T&gt;</c>, otherwise <see langword="null"/>.
    /// </summary>
    public ITypeSymbol? Result { get; init; }
}

/// <summary>
/// Something wrong in the declaration of a contract, for the analyzer to report.
/// </summary>
/// <param name="descriptor">What is wrong.</param>
/// <param name="symbol">Where: the interface or the member.</param>
/// <param name="arguments">The arguments of the descriptor's message.</param>
internal sealed class ContractProblem(DiagnosticDescriptor descriptor, ISymbol symbol, params object[] arguments)
{
    /// <summary>
    /// Makes the diagnostic, at the symbol's declaration when that is in this compilation.
    /// </summary>
    /// <returns>The diagnostic.</returns>
    public Diagnostic ToDiagnostic() => Diagnostic.Create(descriptor, symbol.Locations.FirstOrDefault(), arguments);
}

/// <summary>
/// A room contract read from its interface: one reading for the generators and for the analyzer, so that they
/// cannot disagree about what a contract says.
/// </summary>
internal sealed class Contract
{
    /// <summary>
    /// The names a room proxy has whatever its contract.
    /// </summary>
    private static readonly string[] s_proxyMembers = ["Room", "RoomType", "JoinAsync"];

    private Contract(INamedTypeSymbol contract, string roomType, ITypeSymbol? view)
    {
        Interface = contract;
        RoomType = roomType;
        View = view;
    }

    /// <summary>
    /// The interface that has <c>[RoomContract]</c>.
    /// </summary>
    public INamedTypeSymbol Interface { get; }

    /// <summary>
    /// The room type the contract names.
    /// </summary>
    public string RoomType { get; }

    /// <summary>
    /// The type of the room's view, or <see langword="null"/> when the contract names none.
    /// </summary>
    public ITypeSymbol? View { get; }

    /// <summary>
    /// The commands that are well formed, in the order they are declared. A member with a problem is left out.
    /// </summary>
    public List<ContractMember> Commands { get; } = [];

    /// <summary>
    /// The events that are well formed, in the order they are declared. A member with a problem is left out.
    /// </summary>
    public List<ContractMember> Events { get; } = [];

    /// <summary>
    /// What is wrong in the declaration.
    /// </summary>
    public List<ContractProblem> Problems { get; } = [];

    /// <summary>
    /// False for a contract nothing can be generated from: a generic one.
    /// </summary>
    public bool IsUsable => !Interface.IsGenericType;

    /// <summary>
    /// The name of the interface for a message, such as <c>IChessRoom</c>.
    /// </summary>
    public string DisplayName => Interface.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    /// <summary>
    /// Finds the command with the wire name <paramref name="name"/>.
    /// </summary>
    /// <param name="name">The command name.</param>
    /// <returns>The command, or <see langword="null"/> when the contract declares none of that name.</returns>
    public ContractMember? FindCommand(string name) => Commands.Find(command => command.Name == name);

    /// <summary>
    /// Finds the event with the wire name <paramref name="name"/>.
    /// </summary>
    /// <param name="name">The event name.</param>
    /// <returns>The event, or <see langword="null"/> when the contract declares none of that name.</returns>
    public ContractMember? FindEvent(string name) => Events.Find(@event => @event.Name == name);

    /// <summary>
    /// Reads the contract <paramref name="type"/> declares.
    /// </summary>
    /// <param name="type">The type a <c>typeof</c> named, or the type that has the attribute.</param>
    /// <returns>The contract, or <see langword="null"/> when the type is not an interface with <c>[RoomContract]</c>.</returns>
    public static Contract? Read(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Interface } contractType
            || contractType.FindAttribute(Names.RoomContractAttribute) is not { } attribute)
        {
            return null;
        }

        string roomType = attribute.ConstructorArguments is [{ Value: string named }] ? named : "";
        ITypeSymbol? view = null;
        foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
        {
            if (argument.Key == "View")
            {
                view = argument.Value.Value as ITypeSymbol;
            }
        }

        Contract contract = new(contractType, roomType, view);
        if (!Names.IsValidSegment(roomType))
        {
            contract.Problems.Add(new ContractProblem(Diagnostics.InvalidRoomType, contractType, roomType));
        }

        if (contractType.IsGenericType)
        {
            contract.Problems.Add(new ContractProblem(Diagnostics.GenericContract, contractType, contract.DisplayName));
        }

        HashSet<string> proxyMembers = new(s_proxyMembers, StringComparer.Ordinal);
        contract.ReadMembers(contractType, proxyMembers);
        foreach (INamedTypeSymbol inherited in contractType.AllInterfaces)
        {
            contract.ReadMembers(inherited, proxyMembers);
        }

        return contract;
    }

    private void ReadMembers(INamedTypeSymbol declaring, HashSet<string> proxyMembers)
    {
        foreach (ISymbol member in declaring.GetMembers())
        {
            // A constant or a static helper says nothing about the wire. Accessors come with their property or event.
            if (member.IsStatic || member.IsImplicitlyDeclared
                || member is IMethodSymbol { MethodKind: not MethodKind.Ordinary } or INamedTypeSymbol)
            {
                continue;
            }

            AttributeData? command = member.FindAttribute(Names.RoomCommandAttribute);
            AttributeData? @event = member.FindAttribute(Names.RoomEventAttribute);
            if (member is not IMethodSymbol method || (command is null) == (@event is null))
            {
                Problems.Add(new ContractProblem(Diagnostics.NotCommandOrEvent, member, member.Name, DisplayName));
                continue;
            }

            if (command is not null)
            {
                ReadCommand(method, command, proxyMembers);
            }
            else
            {
                ReadEvent(method, @event!, proxyMembers); // Not null: exactly one of the two is set, and it is not the command.
            }
        }
    }

    private void ReadCommand(IMethodSymbol method, AttributeData attribute, HashSet<string> proxyMembers)
    {
        string name = attribute.ConstructorArguments is [{ Value: string named }] ? named : "";
        bool valid = true;
        if (!Names.IsValidSegment(name))
        {
            Problems.Add(new ContractProblem(Diagnostics.InvalidName, method, name, "a command"));
            valid = false;
        }

        CommandReturn returns = CommandReturn.Void;
        ITypeSymbol? result = null;
        bool returnsKnown = true;
        if (method.ReturnType.Is("System.Threading.Tasks", "Task"))
        {
            returns = CommandReturn.Task;
        }
        else if (method.ReturnType is INamedTypeSymbol { TypeArguments: [ITypeSymbol of] } task && task.Is("System.Threading.Tasks", "Task`1"))
        {
            returns = CommandReturn.TaskOfResult;
            result = of;
        }
        else
        {
            returnsKnown = method.ReturnsVoid;
        }

        if (!returnsKnown || !HasPayloadShape(method))
        {
            Problems.Add(new ContractProblem(Diagnostics.CommandSignature, method, name));
            valid = false;
        }

        if (valid && FindCommand(name) is not null)
        {
            Problems.Add(new ContractProblem(Diagnostics.DuplicateName, method, DisplayName, "command", name));
            valid = false;
        }

        // The proxy's method has the name of the contract's.
        if (valid && !proxyMembers.Add(method.Name))
        {
            Problems.Add(new ContractProblem(Diagnostics.MemberNameTaken, method, method.Name, method.Name));
            valid = false;
        }

        if (valid)
        {
            Commands.Add(new ContractMember(name, method) { Return = returns, Result = result });
        }
    }

    private void ReadEvent(IMethodSymbol method, AttributeData attribute, HashSet<string> proxyMembers)
    {
        string name = attribute.ConstructorArguments is [{ Value: string named }] ? named : "";
        bool valid = true;
        if (!Names.IsValidSegment(name))
        {
            Problems.Add(new ContractProblem(Diagnostics.InvalidName, method, name, "an event"));
            valid = false;
        }

        if (!method.ReturnsVoid || !HasPayloadShape(method))
        {
            Problems.Add(new ContractProblem(Diagnostics.EventSignature, method, name));
            valid = false;
        }

        if (valid && FindEvent(name) is not null)
        {
            Problems.Add(new ContractProblem(Diagnostics.DuplicateName, method, DisplayName, "event", name));
            valid = false;
        }

        // The proxy subscribes to the event Moved with OnMoved.
        if (valid && !proxyMembers.Add("On" + method.Name))
        {
            Problems.Add(new ContractProblem(Diagnostics.MemberNameTaken, method, method.Name, "On" + method.Name));
            valid = false;
        }

        if (valid)
        {
            Events.Add(new ContractMember(name, method));
        }
    }

    private static bool HasPayloadShape(IMethodSymbol method) =>
        !method.IsGenericMethod
        && method.Parameters.Length <= 1
        && method.Parameters.All(parameter => parameter.RefKind == RefKind.None && !parameter.IsParams);
}
