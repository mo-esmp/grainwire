using System.Diagnostics;

namespace GrainWire.Tests.Contracts;

/// <summary>Never beside another collection: a build takes every core, and the gateway tests depend on real time.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BuildCollection
{
    public const string Name = "build";
}

/// <summary>
/// The TypeScript file of a contract project that builds for .NET 10 and .NET 11 (GrainWire.Contracts.targets). Each test
/// builds a small project with the .NET SDK, in a folder of its own, from the sources of the attributes, the generator and
/// the targets file.
/// </summary>
[Collection(BuildCollection.Name)]
public sealed class TypeScriptFileOfSeveralFrameworksTests : IDisposable
{
    /// <summary>A contract whose payload has the property <c>extra</c> on .NET 11 only, when DIFFER is defined.</summary>
    private const string Contract = """
        using System.Threading.Tasks;
        using GrainWire;

        [RoomContract("count")]
        public interface ICountRoom
        {
            [RoomCommand("add")]
            Task Add(AddRequest request);
        }

        public sealed record AddRequest(int By)
        {
        #if DIFFER && NET11_0_OR_GREATER
            public int? Extra { get; init; }
        #endif
        }
        """;

    private readonly string _folder = Directory.CreateTempSubdirectory("grainwire-contracts-").FullName;

    private string TypeScriptFile => Path.Combine(_folder, "room.ts");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public async Task Contracts_that_are_alike_are_written_once_and_the_file_is_left_alone_after_that()
    {
        WriteProject(differ: false);

        (int exitCode, string output) = await BuildAsync();
        Assert.True(exitCode == 0, output);
        Assert.Contains("\"add\": { data: AddRequest;", await File.ReadAllTextAsync(TypeScriptFile), StringComparison.Ordinal);

        DateTime written = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(TypeScriptFile, written);
        (exitCode, output) = await BuildAsync("--no-incremental");
        Assert.True(exitCode == 0, output);
        Assert.Equal(written, File.GetLastWriteTimeUtc(TypeScriptFile));
    }

    [Fact]
    public async Task Contracts_that_differ_fail_the_build_and_the_message_names_the_frameworks()
    {
        WriteProject(differ: true);

        (int exitCode, string output) = await BuildAsync();

        Assert.NotEqual(0, exitCode);
        Assert.Contains("error GW1003", output, StringComparison.Ordinal);
        Assert.Contains("for net10.0 and for net11.0", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("net10.0", false)]
    [InlineData("net11.0", true)]
    public async Task Contracts_that_differ_are_written_from_the_framework_the_project_names(string framework, bool hasExtra)
    {
        WriteProject(differ: true, framework);

        (int exitCode, string output) = await BuildAsync();

        Assert.True(exitCode == 0, output);
        Assert.Equal(hasExtra, (await File.ReadAllTextAsync(TypeScriptFile)).Contains("extra", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_framework_the_project_does_not_build_for_is_an_error()
    {
        WriteProject(differ: false, "net9.0");

        (int exitCode, string output) = await BuildAsync();

        Assert.NotEqual(0, exitCode);
        Assert.Contains("error GW1004", output, StringComparison.Ordinal);
        Assert.False(File.Exists(TypeScriptFile));
    }

    private void WriteProject(bool differ, string? framework = null)
    {
        string sources = Path.Combine(AppContext.BaseDirectory, "sources", "GrainWire.Contracts");
        string targets = Path.Combine(AppContext.BaseDirectory, "contracts", "GrainWire.Contracts.targets");
        string generator = Path.Combine(AppContext.BaseDirectory, "GrainWire.Contracts.Generators.dll");
        File.WriteAllText(Path.Combine(_folder, "Contract.cs"), Contract);
        File.WriteAllText(Path.Combine(_folder, "Count.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFrameworks>net10.0;net11.0</TargetFrameworks>
                <Nullable>enable</Nullable>
                <DefineConstants>$(DefineConstants){(differ ? ";DIFFER" : "")}</DefineConstants>
                <GrainWireTypeScriptFile>room.ts</GrainWireTypeScriptFile>
                <GrainWireTypeScriptFramework>{framework}</GrainWireTypeScriptFramework>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="{sources}/*.cs" />
                <Using Include="System" />
                <Analyzer Include="{generator}" />
              </ItemGroup>
              <Import Project="{targets}" />
            </Project>
            """);
    }

    /// <summary>Builds the project, and returns the exit code and all the build wrote. Nothing it starts outlives it.</summary>
    private async Task<(int ExitCode, string Output)> BuildAsync(params string[] options)
    {
        ProcessStartInfo start = new("dotnet")
        {
            WorkingDirectory = _folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in (string[])["build", "-m:2", "-nodeReuse:false", "-p:UseSharedCompilation=false", .. options])
        {
            start.ArgumentList.Add(argument);
        }

        // The build that runs these tests leaves the paths of its own SDK in the environment.
        foreach (string name in start.Environment.Keys.Where(static key => key.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(name);
        }

        start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        using Process build = Process.Start(start)!;   // never null for an executable started without the shell
        using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(3));
        try
        {
            Task<string> output = build.StandardOutput.ReadToEndAsync(timeout.Token);
            Task<string> errors = build.StandardError.ReadToEndAsync(timeout.Token);
            await build.WaitForExitAsync(timeout.Token);
            return (build.ExitCode, await output + await errors);
        }
        finally
        {
            if (!build.HasExited)
            {
                build.Kill(entireProcessTree: true);
            }
        }
    }
}
