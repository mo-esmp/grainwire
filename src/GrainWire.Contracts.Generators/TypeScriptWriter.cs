using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// A command or an event of a contract, as TypeScript.
/// </summary>
/// <param name="Name">The name on the wire.</param>
/// <param name="Data">The type of the payload; <c>void</c> for none.</param>
/// <param name="Result">The type of a command's result; <c>void</c> for none. Not used for an event.</param>
/// <param name="Summary">The summary of the contract's method, when the compiler has it.</param>
internal sealed record TsMember(string Name, string Data, string Result, string? Summary);

/// <summary>
/// A contract as TypeScript, with the types it needs declared.
/// </summary>
/// <param name="Name">The TypeScript name: the interface's, without the I that starts it.</param>
/// <param name="Source">The full name of the interface.</param>
/// <param name="RoomType">The room type.</param>
/// <param name="View">The type of the view; <c>unknown</c> when the contract names none.</param>
/// <param name="Summary">The summary of the interface, when the compiler has it.</param>
/// <param name="Commands">The commands.</param>
/// <param name="Events">The events.</param>
/// <param name="Types">The types the contract's payloads, results and view reach.</param>
internal sealed record TsContract(
    string Name, string Source, string RoomType, string View, string? Summary, EquatableArray<TsMember> Commands,
    EquatableArray<TsMember> Events, EquatableArray<TsDeclaration> Types)
{
    /// <summary>
    /// Reads the contract the attribute is on.
    /// </summary>
    /// <param name="context">The interface and its attribute.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>The model, or <see langword="null"/> when nothing can be written: the analyzer says why.</returns>
    public static TsContract? Create(GeneratorAttributeSyntaxContext context, CancellationToken cancellationToken)
    {
        if (Contract.Read(context.TargetSymbol as ITypeSymbol) is not { IsUsable: true } contract)
        {
            return null;
        }

        TypeScriptTypes types = new(cancellationToken);
        string view = contract.View is null ? "unknown" : types.MapReceived(contract.View);
        EquatableArray<TsMember> commands = contract.Commands.Select(command => new TsMember(
            command.Name,
            command.Payload is null ? "void" : types.Map(command.Payload),
            command.Result is null ? "void" : types.MapReceived(command.Result),
            Docs.Summary(command.Method, cancellationToken))).ToEquatableArray();
        EquatableArray<TsMember> events = contract.Events.Select(@event => new TsMember(
            @event.Name,
            @event.Payload is null ? "void" : types.MapReceived(@event.Payload),
            "void",
            Docs.Summary(@event.Method, cancellationToken))).ToEquatableArray();

        // IChessRoom is ChessRoom in TypeScript, where interfaces take no I.
        string name = contract.Interface.Name;
        if (name.Length > 2 && name[0] == 'I' && char.IsUpper(name[1]))
        {
            name = name.Substring(1);
        }

        return new TsContract(
            name,
            contract.Interface.ToDisplayString(),
            contract.RoomType,
            view,
            Docs.Summary(contract.Interface, cancellationToken),
            commands,
            events,
            types.Declarations.ToEquatableArray());
    }
}

/// <summary>
/// Writes the TypeScript file of a project's contracts.
/// </summary>
internal static class TypeScriptWriter
{
    /// <summary>
    /// What starts every line of the C# source that carries the file to disk. The target in
    /// <c>GrainWire.Contracts.targets</c> removes it.
    /// </summary>
    public const string LineMarker = "//|";

    /// <summary>
    /// The C# source of a project that asks for the file and declares no contract. No line of it starts with
    /// <see cref="LineMarker"/>, which is how the target tells it from a file to copy.
    /// </summary>
    public const string NoContracts = "// GrainWireTypeScriptFile is set, and this project declares no [RoomContract] interface.";

    /// <summary>
    /// Writes the file: the payload types by name, then the contracts by name.
    /// </summary>
    /// <param name="contracts">The contracts of the project.</param>
    /// <param name="assemblyName">The project's assembly, for the header.</param>
    /// <param name="clashes">Receives every pair of .NET types that would have one TypeScript name, with that name.</param>
    /// <returns>The TypeScript, without a line break at its end.</returns>
    public static string Write(ImmutableArray<TsContract> contracts, string? assemblyName, List<(string First, string Second, string Name)> clashes)
    {
        // Sorted, so that the file does not depend on the order in which the compiler found the contracts.
        SortedDictionary<string, TsDeclaration> types = new(StringComparer.Ordinal);
        SortedDictionary<string, TsContract> byName = new(StringComparer.Ordinal);
        foreach (TsContract contract in contracts.OrderBy(contract => contract.Source, StringComparer.Ordinal))
        {
            if (byName.TryGetValue(contract.Name, out TsContract? taken))
            {
                clashes.Add((taken.Source, contract.Source, contract.Name));
                continue;
            }

            byName.Add(contract.Name, contract);
            foreach (TsDeclaration type in contract.Types)
            {
                if (!types.TryGetValue(type.Name, out TsDeclaration? declared))
                {
                    types.Add(type.Name, type);
                }
                else if (declared.Key != type.Key)
                {
                    clashes.Add((Display(declared.Key), Display(type.Key), type.Name));
                }
            }
        }

        foreach (TsContract contract in byName.Values)
        {
            if (types.TryGetValue(contract.Name, out TsDeclaration? declared))
            {
                clashes.Add((Display(declared.Key), contract.Source, contract.Name));
            }
        }

        StringBuilder text = new();
        text.Append("// <auto-generated>\n");
        text.Append("//   Written by GrainWire from the room contracts of ").Append(assemblyName ?? "the project")
            .Append(". Do not edit: the next build writes it again.\n");
        text.Append("// </auto-generated>\n");
        text.Append("/* eslint-disable */\n\n");
        text.Append("import type { RoomDefinition } from \"@grainwire/client\";\n");
        foreach (TsDeclaration type in types.Values)
        {
            text.Append('\n').Append(type.Text).Append('\n');
        }

        foreach (TsContract contract in byName.Values)
        {
            if (types.ContainsKey(contract.Name))
            {
                continue;
            }

            text.Append('\n');
            TypeScriptTypes.AppendComment(text, "", contract.Summary ?? $"The contract of the room type \"{contract.RoomType}\".");
            text.Append("export interface ").Append(contract.Name).Append(" {\n");
            text.Append("  view: ").Append(contract.View).Append(";\n");
            text.Append("  commands: {");
            foreach (TsMember command in contract.Commands)
            {
                text.Append('\n');
                TypeScriptTypes.AppendComment(text, "    ", command.Summary);
                text.Append("    ").Append(TypeScriptTypes.Quote(command.Name)).Append(": { data: ").Append(command.Data)
                    .Append("; result: ").Append(command.Result).Append(" };");
            }

            text.Append(contract.Commands.Count == 0 ? "};\n" : "\n  };\n");
            text.Append("  events: {");
            foreach (TsMember @event in contract.Events)
            {
                text.Append('\n');
                TypeScriptTypes.AppendComment(text, "    ", @event.Summary);
                text.Append("    ").Append(TypeScriptTypes.Quote(@event.Name)).Append(": ").Append(@event.Data).Append(';');
            }

            text.Append(contract.Events.Count == 0 ? "};\n" : "\n  };\n");
            text.Append("}\n\n");
            text.Append("/** The room type \"").Append(contract.RoomType).Append("\" with its contract: pass it to `client.join`. */\n");
            text.Append("export const ").Append(contract.Name).Append(": RoomDefinition<").Append(contract.Name)
                .Append("> = { type: ").Append(TypeScriptTypes.Quote(contract.RoomType)).Append(" };\n");
        }

        return text.ToString().TrimEnd('\n');
    }

    /// <summary>
    /// Wraps <paramref name="typeScript"/> in a C# source that holds only comments: the one kind of file a generator
    /// can give the compiler to write to disk.
    /// </summary>
    /// <param name="typeScript">The TypeScript.</param>
    /// <returns>The C# source.</returns>
    public static string AsSource(string typeScript) =>
        LineMarker + typeScript.Replace("\n", "\n" + LineMarker);

    private static string Display(string key) => key.StartsWith("global::", StringComparison.Ordinal) ? key.Substring(8) : key;
}
