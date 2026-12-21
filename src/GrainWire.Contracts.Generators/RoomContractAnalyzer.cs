using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// Fails the build when a room contract is not well formed, when a room does not handle its contract's commands
/// as declared or sends an event the contract does not declare, and when <c>[RoomProxy]</c> or
/// <c>[ImplementsContract]</c> is on something it cannot be on.
/// </summary>
/// <remarks>
/// It does nothing in a compilation that cannot see <c>[RoomContract]</c>. In one that can, it looks at the
/// attributes of each type, and at the calls inside a type only when that type is a room with a contract.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class RoomContractAnalyzer : DiagnosticAnalyzer
{
    // The bit of CommandSenders.Members, the default of [OnMessage]'s From.
    private const int Members = 1;

    // With the question mark of a type that may be null: a message may be about nothing else.
    private static readonly SymbolDisplayFormat s_display = SymbolDisplayFormat.MinimallyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.MinimallyQualifiedFormat.MiscellaneousOptions
        | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => Diagnostics.ForAnalyzer;

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static compilation =>
        {
            if (compilation.Compilation.GetTypeByMetadataName(Names.RoomContractAttribute) is null)
            {
                return;
            }

            compilation.RegisterSymbolStartAction(static symbol => Start(symbol), SymbolKind.NamedType);
        });
    }

    private static void Start(SymbolStartAnalysisContext context)
    {
        INamedTypeSymbol type = (INamedTypeSymbol)context.Symbol;
        foreach (AttributeData attribute in type.GetAttributes())
        {
            if (attribute.AttributeClass.IsNamed(Names.RoomContractAttribute))
            {
                if (Contract.Read(type) is { Problems.Count: > 0 } contract)
                {
                    context.RegisterSymbolEndAction(end =>
                    {
                        foreach (ContractProblem problem in contract.Problems)
                        {
                            end.ReportDiagnostic(problem.ToDiagnostic());
                        }
                    });
                }
            }
            else if (attribute.AttributeClass.IsNamed(Names.RoomProxyAttribute))
            {
                context.RegisterSymbolEndAction(end => AnalyzeProxy(end, type, attribute));
            }
            else if (attribute.AttributeClass.IsNamed(Names.ImplementsContractAttribute))
            {
                StartRoom(context, type, attribute);
            }
        }
    }

    private static Location LocationOf(AttributeData attribute, ISymbol fallback) =>
        attribute.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? fallback.Locations.FirstOrDefault() ?? Location.None;

    /// <summary>
    /// Where to report something about <paramref name="symbol"/>: at its declaration, or at
    /// <paramref name="fallback"/> when it is declared in another assembly.
    /// </summary>
    private static Location LocationOf(ISymbol symbol, ISymbol fallback) =>
        symbol.Locations.FirstOrDefault(location => location.IsInSource)
        ?? fallback.Locations.FirstOrDefault()
        ?? Location.None;

    private static Contract? ReadNamed(AttributeData attribute, ISymbol target, Action<Diagnostic> report)
    {
        ITypeSymbol? named = attribute.ConstructorArguments is [{ Value: ITypeSymbol found }] ? found : null;
        Contract? contract = Contract.Read(named);
        if (contract is null && named is not { TypeKind: TypeKind.Error })
        {
            report(Diagnostic.Create(Diagnostics.NotAContract, LocationOf(attribute, target),
                named?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "null"));
        }

        return contract;
    }

    private static void AnalyzeProxy(SymbolAnalysisContext context, INamedTypeSymbol type, AttributeData attribute)
    {
        if (type is not { TypeKind: TypeKind.Class, IsStatic: false, IsRecord: false })
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotAProxyClass, LocationOf(attribute, type), type.Name));
            return;
        }

        ReadNamed(attribute, type, context.ReportDiagnostic);
    }

    private static void StartRoom(SymbolStartAnalysisContext context, INamedTypeSymbol room, AttributeData attribute)
    {
        if (room is not { TypeKind: TypeKind.Class, IsStatic: false } || !room.DerivesFromRoomGrain())
        {
            context.RegisterSymbolEndAction(end =>
                end.ReportDiagnostic(Diagnostic.Create(Diagnostics.NotARoom, LocationOf(attribute, room), room.Name)));
            return;
        }

        List<Diagnostic> early = [];
        Contract? contract = ReadNamed(attribute, room, early.Add);
        if (contract is null)
        {
            context.RegisterSymbolEndAction(end => early.ForEach(end.ReportDiagnostic));
            return;
        }

        Compilation compilation = context.Compilation;
        context.RegisterSymbolEndAction(end => AnalyzeHandlers(end, room, contract));
        context.RegisterOperationAction(operation => AnalyzeSend(operation, room, contract, compilation), OperationKind.Invocation);
    }

    private static void AnalyzeHandlers(SymbolAnalysisContext context, INamedTypeSymbol room, Contract contract)
    {
        Compilation compilation = context.Compilation;
        if (room.FindAttribute(Names.RoomTypeAttribute) is { ConstructorArguments: [{ Value: string roomType }] } typeAttribute
            && roomType != contract.RoomType)
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.RoomTypeMismatch, LocationOf(typeAttribute, room),
                room.Name, roomType, contract.DisplayName, contract.RoomType));
        }

        // The handlers the room finds when it runs (RoomTypeInfo): the instance methods of the class and those it
        // inherits, which leaves out a static method and a private one of a base class. The room's own win over
        // those of its base classes.
        Dictionary<string, (IMethodSymbol Method, int From)> handlers = new(StringComparer.Ordinal);
        bool overridesOnCommand = false;
        for (INamedTypeSymbol? current = room; current is not null && !current.IsRoomGrain(); current = current.BaseType)
        {
            foreach (IMethodSymbol method in current.GetMembers().OfType<IMethodSymbol>())
            {
                overridesOnCommand |= method is { Name: "OnCommand", IsOverride: true, Parameters.Length: 3 };
                if (method.IsStatic || method.MethodKind != MethodKind.Ordinary
                    || (method.DeclaredAccessibility == Accessibility.Private && !SymbolEqualityComparer.Default.Equals(current, room)))
                {
                    continue;
                }

                if (FindOnMessage(method) is not { ConstructorArguments: [{ Value: string name }] } onMessage || handlers.ContainsKey(name))
                {
                    continue;
                }

                int from = Members;
                foreach (KeyValuePair<string, TypedConstant> argument in onMessage.NamedArguments)
                {
                    if (argument.Key == "From" && argument.Value.Value is int senders)
                    {
                        from = senders;
                    }
                }

                handlers.Add(name, (method, from));
            }
        }

        foreach (ContractMember command in contract.Commands)
        {
            if (!handlers.TryGetValue(command.Name, out (IMethodSymbol Method, int From) handler))
            {
                // OnCommand takes any name, and what it does with one cannot be seen from here.
                if (!overridesOnCommand)
                {
                    context.ReportDiagnostic(Diagnostic.Create(Diagnostics.MissingHandler, room.Locations.FirstOrDefault(),
                        room.Name, command.Name, contract.DisplayName));
                }

                continue;
            }

            Location location = LocationOf(handler.Method, room);
            if ((handler.From & Members) == 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.MissingHandler, location, room.Name, command.Name, contract.DisplayName));
                continue;
            }

            CheckPayload(context, compilation, contract, command, handler.Method, location);
            CheckResult(context, compilation, contract, command, handler.Method, location);
        }

        foreach (KeyValuePair<string, (IMethodSymbol Method, int From)> handler in handlers)
        {
            if ((handler.Value.From & Members) != 0 && contract.FindCommand(handler.Key) is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.HandlerNotInContract, LocationOf(handler.Value.Method, room),
                    handler.Key, contract.DisplayName));
            }
        }
    }

    /// <summary>
    /// The event whose generated sender is named <paramref name="method"/>: <c>Broadcast{Event}</c> or
    /// <c>Send{Event}To</c>.
    /// </summary>
    private static ContractMember? FindSender(Contract contract, string method)
    {
        foreach (ContractMember declared in contract.Events)
        {
            if (method == "Broadcast" + declared.Method.Name || method == "Send" + declared.Method.Name + "To")
            {
                return declared;
            }
        }

        return null;
    }

    /// <summary>
    /// The <c>[OnMessage]</c> of <paramref name="method"/>, or of the method it overrides: the attribute is inherited.
    /// </summary>
    private static AttributeData? FindOnMessage(IMethodSymbol method)
    {
        for (IMethodSymbol? current = method; current is not null; current = current.OverriddenMethod)
        {
            if (current.FindAttribute(Names.OnMessageAttribute) is { } attribute)
            {
                return attribute;
            }
        }

        return null;
    }

    private static void CheckPayload(SymbolAnalysisContext context, Compilation compilation, Contract contract,
        ContractMember command, IMethodSymbol handler, Location location)
    {
        // A handler takes the sender first, if it wants it, and then the payload, if the command has one.
        ImmutableArray<IParameterSymbol> parameters = handler.Parameters;
        int first = parameters.Length > 0 && parameters[0].Type.Is("GrainWire", "PlayerId") ? 1 : 0;
        if (parameters.Length - first > 1)
        {
            return; // Not a handler the room accepts: it says so itself when the silo starts.
        }

        ITypeSymbol? taken = parameters.Length - first == 1 ? parameters[first].Type : null;
        if (command.Payload is null && taken is null)
        {
            return;
        }

        if (command.Payload is null || taken is null || !Fits(compilation, command.Payload, taken))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.HandlerPayloadMismatch, location, command.Name,
                taken is null ? "takes no payload" : $"takes a payload of type '{Display(taken)}'",
                contract.DisplayName,
                command.Payload is null ? "no payload" : $"a payload of type '{Display(command.Payload)}'"));
        }
    }

    private static void CheckResult(SymbolAnalysisContext context, Compilation compilation, Contract contract,
        ContractMember command, IMethodSymbol handler, Location location)
    {
        // A contract that declares no result does not care what the handler returns: no client reads it.
        if (command.Result is null)
        {
            return;
        }

        ITypeSymbol? returned = handler.ReturnsVoid ? null : handler.ReturnType;
        if (returned.Is("System.Threading.Tasks", "Task") || returned.Is("System.Threading.Tasks", "ValueTask"))
        {
            returned = null;
        }
        else if (returned is INamedTypeSymbol { TypeArguments: [ITypeSymbol of] } task
                 && (task.Is("System.Threading.Tasks", "Task`1") || task.Is("System.Threading.Tasks", "ValueTask`1")))
        {
            returned = of;
        }

        if (returned is null || !Fits(compilation, returned, command.Result))
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.HandlerResultMismatch, location, command.Name,
                returned is null ? "returns no result" : $"returns '{Display(returned)}'",
                contract.DisplayName, Display(command.Result)));
        }
    }

    private static void AnalyzeSend(OperationAnalysisContext context, INamedTypeSymbol room, Contract contract, Compilation compilation)
    {
        IInvocationOperation invocation = (IInvocationOperation)context.Operation;
        IMethodSymbol method = invocation.TargetMethod;
        IArgumentOperation? name = null;
        IArgumentOperation? data = null;
        foreach (IArgumentOperation argument in invocation.Arguments)
        {
            switch (argument.Parameter?.Name)
            {
                case "name":
                    name = argument;
                    break;
                case "data":
                    data = argument;
                    break;
            }
        }

        string eventName;
        ContractMember? declared;
        if (method.Name is "Broadcast" or "SendTo" && method.ContainingType.IsRoomGrain())
        {
            // A name that is computed cannot be checked: only what the source spells out.
            if (name?.Value.ConstantValue is not { HasValue: true, Value: string spelled })
            {
                return;
            }

            eventName = spelled;
            declared = contract.FindEvent(eventName);
            if (declared is null)
            {
                context.ReportDiagnostic(Diagnostic.Create(Diagnostics.EventNotInContract, name.Syntax.GetLocation(), eventName, contract.DisplayName));
                return;
            }
        }
        else if (SymbolEqualityComparer.Default.Equals(method.ContainingType, room) && FindSender(contract, method.Name) is { } sender)
        {
            // A sender the generator wrote. The compiler has checked the argument against the parameter, and takes
            // a byte[] for a list of bytes; what is sent is the value as it is, whatever the parameter calls it.
            declared = sender;
            eventName = sender.Name;
        }
        else
        {
            return;
        }

        // The argument is converted to object on its way in. What was written is underneath.
        IOperation? sent = data is null or { ArgumentKind: ArgumentKind.DefaultValue } ? null : data.Value;
        while (sent is IConversionOperation { IsImplicit: true } conversion)
        {
            sent = conversion.Operand;
        }

        ITypeSymbol? sentType = sent is null or { ConstantValue: { HasValue: true, Value: null } } ? null : sent.Type;
        if (sentType is null)
        {
            // Nothing is sent. That is right for an event without data, and for one whose data may be null.
            if (declared.Payload is null || MayBeNull(declared.Payload) || !SaysWhetherNull(declared.Payload))
            {
                return;
            }
        }
        else if (declared.Payload is not null)
        {
            // What the compiler knows at this point, not what the variable was declared as: a value that was
            // checked for null is not one that may be null.
            bool mayBeNull = sentType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                             || invocation.SemanticModel?.GetTypeInfo(sent!.Syntax, context.CancellationToken).Nullability.FlowState == NullableFlowState.MaybeNull;
            if (Fits(compilation, sentType, declared.Payload, mayBeNull))
            {
                return;
            }
        }

        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.EventDataMismatch, (data ?? name ?? invocation.Arguments.FirstOrDefault())?.Syntax.GetLocation() ?? invocation.Syntax.GetLocation(), eventName,
            sentType is null ? "without data" : $"with data of type '{Display(sentType)}'",
            contract.DisplayName,
            declared.Payload is null ? "no data" : $"data of type '{Display(declared.Payload)}'"));
    }

    /// <summary>
    /// True when a value of <paramref name="from"/> may travel as one of <paramref name="to"/>: the room or the
    /// client on the other side reads it as <paramref name="to"/>, and the generated types promise that.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The compiler must take the one for the other without an operator the app wrote, which the serializer does
    /// not call. And the two must be the same in JSON: an implicit conversion is not enough, since a
    /// <c>byte[]</c> is an <c>IReadOnlyList&lt;byte&gt;</c> to the compiler, and a Base64 string where the other
    /// side reads an array of numbers. Last, a value that may be null does not fit where none is expected.
    /// </para>
    /// <para>
    /// Types from code that has nullable annotations off say nothing about null, and are not held to it.
    /// </para>
    /// </remarks>
    private static bool Fits(Compilation compilation, ITypeSymbol from, ITypeSymbol to, bool fromMayBeNull)
    {
        if (to.SpecialType == SpecialType.System_Object)
        {
            return true; // Declared as anything at all.
        }

        if (fromMayBeNull && !MayBeNull(to) && SaysWhetherNull(to))
        {
            return false;
        }

        CommonConversion conversion = compilation.ClassifyCommonConversion(from, to);
        if (conversion is not { Exists: true, IsImplicit: true, IsUserDefined: false })
        {
            return false;
        }

        WireShape sent = WireShape.Of(from);
        WireShape read = WireShape.Of(to);
        if (sent.Kind != read.Kind)
        {
            return false;
        }

        // An array of arrays, a map of lists: what holds for the whole holds for what is inside.
        return sent.Kind is not (WireKind.Array or WireKind.Map or WireKind.Pair)
               || (Inside(compilation, sent.Value, read.Value) && Inside(compilation, sent.Key, read.Key));
    }

    private static bool Fits(Compilation compilation, ITypeSymbol from, ITypeSymbol to) =>
        Fits(compilation, from, to, MayBeNull(from));

    private static bool Inside(Compilation compilation, ITypeSymbol? from, ITypeSymbol? to) =>
        to is null || (from is not null && Fits(compilation, from, to));

    /// <summary>
    /// True when the type says that its value may be null: <c>string?</c>, <c>int?</c>.
    /// </summary>
    private static bool MayBeNull(ITypeSymbol type) => TypeScriptTypes.IsNullable(type);

    /// <summary>
    /// False for a reference type from code with nullable annotations off, which may be null and does not say so.
    /// </summary>
    private static bool SaysWhetherNull(ITypeSymbol type) =>
        type.IsValueType || type.NullableAnnotation != NullableAnnotation.None;

    private static string Display(ITypeSymbol type) => type.ToDisplayString(s_display);
}
