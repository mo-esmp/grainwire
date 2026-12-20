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
        context.RegisterOperationAction(operation => AnalyzeSend(operation, contract, compilation), OperationKind.Invocation);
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

        // The room's own handlers win over those of its base classes, as they do when the room runs.
        Dictionary<string, (IMethodSymbol Method, int From)> handlers = new(StringComparer.Ordinal);
        bool overridesOnCommand = false;
        for (INamedTypeSymbol? current = room; current is not null && !current.IsRoomGrain(); current = current.BaseType)
        {
            foreach (IMethodSymbol method in current.GetMembers().OfType<IMethodSymbol>())
            {
                overridesOnCommand |= method is { Name: "OnCommand", IsOverride: true, Parameters.Length: 3 };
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

    private static void AnalyzeSend(OperationAnalysisContext context, Contract contract, Compilation compilation)
    {
        IInvocationOperation invocation = (IInvocationOperation)context.Operation;
        IMethodSymbol method = invocation.TargetMethod;
        if (method.Name is not ("Broadcast" or "SendTo") || !method.ContainingType.IsRoomGrain())
        {
            return;
        }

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

        // A name that is computed cannot be checked: only what the source spells out.
        if (name?.Value.ConstantValue is not { HasValue: true, Value: string eventName })
        {
            return;
        }

        if (contract.FindEvent(eventName) is not { } declared)
        {
            context.ReportDiagnostic(Diagnostic.Create(Diagnostics.EventNotInContract, name.Syntax.GetLocation(), eventName, contract.DisplayName));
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
            if (declared.Payload is null || TypeScriptTypes.IsNullable(declared.Payload))
            {
                return;
            }
        }
        else if (declared.Payload is not null && Fits(compilation, sentType, declared.Payload))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(Diagnostics.EventDataMismatch, (data ?? name).Syntax.GetLocation(), eventName,
            sentType is null ? "without data" : $"with data of type '{Display(sentType)}'",
            contract.DisplayName,
            declared.Payload is null ? "no data" : $"data of type '{Display(declared.Payload)}'"));
    }

    /// <summary>
    /// True when a value of <paramref name="from"/> is one of <paramref name="to"/> as it stands: the same type, a
    /// derived one, or the type made nullable. Not through an operator the app wrote, which the serializer does not call.
    /// </summary>
    private static bool Fits(Compilation compilation, ITypeSymbol from, ITypeSymbol to)
    {
        CommonConversion conversion = compilation.ClassifyCommonConversion(from, to);
        return conversion is { Exists: true, IsImplicit: true, IsUserDefined: false };
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
}
