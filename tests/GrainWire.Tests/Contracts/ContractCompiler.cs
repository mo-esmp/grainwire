using System.Collections.Immutable;
using GrainWire.Contracts.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace GrainWire.Tests.Contracts;

/// <summary>
/// Compiles a piece of C# the way a project that references the GrainWire packages would, with the contract generator
/// and analyzer, and tells what they made of it.
/// </summary>
internal static class ContractCompiler
{
    /// <summary>
    /// What a project gets without writing it: the usings the SDK adds, and the GrainWire namespaces.
    /// </summary>
    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using GrainWire;
        global using GrainWire.Client;
        global using Orleans;
        """;

    /// <summary>
    /// The file name of the generated source that carries the TypeScript: the compiler adds <c>.cs</c> to the name
    /// the generator gives it, and the build target looks for the file under that name.
    /// </summary>
    public const string TypeScriptSource = RoomContractGenerator.TypeScriptHintName + ".cs";

    private static readonly CSharpParseOptions s_parse = new(LanguageVersion.CSharp14, DocumentationMode.Diagnose);

    // Everything this test assembly runs with, which is everything a room, a client and a contract compile against.
    // The test assemblies themselves are left out: the sources declare their own rooms.
    private static readonly ImmutableArray<MetadataReference> s_references =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(path => Path.GetFileNameWithoutExtension(path) is not ("GrainWire.Tests" or "GrainWire.TestHost"))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
    ];

    /// <summary>
    /// Compiles <paramref name="source"/> and runs the generator and the analyzer over it.
    /// </summary>
    /// <param name="source">The C# of the project.</param>
    /// <param name="typeScriptFile">The project's <c>GrainWireTypeScriptFile</c>, or null when it sets none.</param>
    /// <param name="assemblyName">The project's assembly name.</param>
    public static async Task<Compiled> RunAsync(string source, string? typeScriptFile = null, string assemblyName = "Sample")
    {
        CSharpCompilation compilation = Compile(assemblyName, source);
        GeneratorDriver driver = Driver(typeScriptFile).RunGeneratorsAndUpdateCompilation(
            compilation, out Compilation generated, out ImmutableArray<Diagnostic> fromGenerator);
        ImmutableArray<Diagnostic> fromAnalyzer = await generated
            .WithAnalyzers([new RoomContractAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();
        GeneratorRunResult run = driver.GetRunResult().Results.Single();
        Assert.Null(run.Exception);
        return new Compiled(
            generated,
            run.GeneratedSources.ToDictionary(file => file.HintName, file => file.SourceText.ToString()),
            [.. fromGenerator, .. fromAnalyzer]);
    }

    /// <summary>
    /// A compilation of <paramref name="sources"/> against the GrainWire packages.
    /// </summary>
    public static CSharpCompilation Compile(string assemblyName, params string[] sources) => CSharpCompilation.Create(
        assemblyName,
        [
            CSharpSyntaxTree.ParseText(Usings, s_parse, "Usings.cs"),
            .. sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, s_parse, $"Source{index}.cs")),
        ],
        s_references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    /// <summary>
    /// The generator, as the compiler would run it in a project with this <c>GrainWireTypeScriptFile</c>.
    /// </summary>
    public static GeneratorDriver Driver(string? typeScriptFile, bool trackSteps = false) => CSharpGeneratorDriver.Create(
        [new RoomContractGenerator().AsSourceGenerator()],
        parseOptions: s_parse,
        optionsProvider: new BuildProperties(typeScriptFile),
        driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackSteps));

    /// <summary>
    /// The TypeScript in a generated source: every line of it starts with the marker the build target removes.
    /// </summary>
    public static string TypeScriptOf(string carrier)
    {
        string[] lines = carrier.Split('\n');
        Assert.All(lines, line => Assert.StartsWith(TypeScriptWriter.LineMarker, line));
        return string.Join('\n', lines.Select(line => line[TypeScriptWriter.LineMarker.Length..]));
    }

    private sealed class BuildProperties(string? typeScriptFile) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Properties(typeScriptFile);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Properties(null);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Properties(null);

        private sealed class Properties(string? typeScriptFile) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, out string value)
            {
                // Not null when it returns true, which is all a caller may rely on.
                value = typeScriptFile!;
                return key == "build_property.GrainWireTypeScriptFile" && typeScriptFile is not null;
            }
        }
    }
}

/// <summary>
/// What became of a compilation: its generated sources and what was reported.
/// </summary>
/// <param name="Compilation">The compilation with the generated sources.</param>
/// <param name="Sources">The generated sources by their file name.</param>
/// <param name="Reported">What the generator and the analyzer reported.</param>
internal sealed record Compiled(Compilation Compilation, Dictionary<string, string> Sources, ImmutableArray<Diagnostic> Reported)
{
    /// <summary>The ids the generator and the analyzer reported, in order of position.</summary>
    public string[] Ids => [.. Reported.OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start).Select(diagnostic => diagnostic.Id)];

    /// <summary>The messages the generator and the analyzer reported, in order of position.</summary>
    public string[] Messages => [.. Reported.OrderBy(diagnostic => diagnostic.Location.SourceSpan.Start).Select(diagnostic => diagnostic.GetMessage())];

    /// <summary>The one generated source whose name ends with <paramref name="suffix"/>.</summary>
    public string Source(string suffix) => Sources.Single(file => file.Key.EndsWith(suffix, StringComparison.Ordinal)).Value;

    /// <summary>The TypeScript the project's build would write.</summary>
    public string TypeScript => ContractCompiler.TypeScriptOf(Sources[ContractCompiler.TypeScriptSource]);

    /// <summary>
    /// Fails unless the whole compiles, and the generated sources compile without a warning: also their
    /// documentation comments, which a project that writes a documentation file has the compiler check.
    /// </summary>
    public void AssertCompiles()
    {
        ImmutableArray<Diagnostic> all = Compilation.GetDiagnostics();
        Assert.Empty(all.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Select(diagnostic => diagnostic.ToString()));
        Assert.Empty(all
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Warning
                                 && diagnostic.Location.SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.Ordinal) == true)
            .Select(diagnostic => diagnostic.ToString()));
    }
}
