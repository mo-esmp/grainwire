using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// Generates, from room contracts: the members of a class with <c>[RoomProxy]</c>, the typed senders of a room with
/// <c>[ImplementsContract]</c>, and, in a project that sets <c>GrainWireTypeScriptFile</c>, the TypeScript of the
/// contracts the project declares.
/// </summary>
/// <remarks>
/// Each of the three starts from the compiler's index of attributes, so a project that uses none of them pays for
/// a lookup. Every model is text compared by value: a change elsewhere in the project generates nothing again.
/// What is wrong with a contract or with its use is reported by <see cref="RoomContractAnalyzer"/>; the generator
/// leaves out what it cannot write.
/// </remarks>
[Generator(LanguageNames.CSharp)]
public sealed class RoomContractGenerator : IIncrementalGenerator
{
    /// <summary>
    /// The name of the generated source that carries the TypeScript. The compiler writes it to disk with
    /// <c>.cs</c> appended, where the target in <c>GrainWire.Contracts.targets</c> looks for it.
    /// </summary>
    internal const string TypeScriptHintName = "RoomContracts.ts";

    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ProxyModel> proxies = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                Names.RoomProxyAttribute,
                static (node, _) => node is ClassDeclarationSyntax,
                static (attributed, _) => ProxyModel.Create(attributed))
            .Where(static model => model is not null)!;
        context.RegisterSourceOutput(proxies, static (output, model) =>
            output.AddSource(model.Shell.HintName, SourceText.From(ProxyWriter.Write(model), Encoding.UTF8)));

        IncrementalValuesProvider<SenderModel> senders = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                Names.ImplementsContractAttribute,
                static (node, _) => node is ClassDeclarationSyntax,
                static (attributed, _) => SenderModel.Create(attributed))
            .Where(static model => model is not null)!;
        context.RegisterSourceOutput(senders, static (output, model) =>
            output.AddSource(model.Shell.HintName, SourceText.From(SenderWriter.Write(model), Encoding.UTF8)));

        IncrementalValuesProvider<TsContract> contracts = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                Names.RoomContractAttribute,
                static (node, _) => node is InterfaceDeclarationSyntax,
                static (attributed, cancellationToken) => TsContract.Create(attributed, cancellationToken))
            .Where(static model => model is not null)!;
        IncrementalValueProvider<bool> wanted = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            options.GlobalOptions.TryGetValue("build_property.GrainWireTypeScriptFile", out string? file)
            && !string.IsNullOrWhiteSpace(file));
        IncrementalValueProvider<string?> assembly = context.CompilationProvider.Select(static (compilation, _) => compilation.AssemblyName);
        context.RegisterSourceOutput(contracts.Collect().Combine(wanted).Combine(assembly), static (output, input) =>
        {
            ((ImmutableArray<TsContract> found, bool isWanted), string? assemblyName) = input;
            if (!isWanted)
            {
                return;
            }

            if (found.IsEmpty)
            {
                // Written all the same, over what an earlier build left there: the target would otherwise go on
                // copying the TypeScript of contracts that are gone.
                output.AddSource(TypeScriptHintName, SourceText.From(TypeScriptWriter.NoContracts, Encoding.UTF8));
                return;
            }

            List<(string First, string Second, string Name)> clashes = [];
            string typeScript = TypeScriptWriter.Write(found, assemblyName, clashes);
            foreach ((string first, string second, string name) in clashes)
            {
                output.ReportDiagnostic(Diagnostic.Create(Diagnostics.TypeScriptNameTaken, Location.None, first, second, name));
            }

            output.AddSource(TypeScriptHintName, SourceText.From(TypeScriptWriter.AsSource(typeScript), Encoding.UTF8));
        });
    }
}
