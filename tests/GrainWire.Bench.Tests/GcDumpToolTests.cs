namespace GrainWire.Bench.Tests;

public sealed class GcDumpToolTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("gcdump-tool-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [Fact]
    public async Task A_dump_that_was_taken_is_kept_and_read_when_its_report_fails()
    {
        string dump = Path.Combine(_directory, "silo-run1.gcdump");
        List<string> logged = [];

        string? failure = await GcDumpTool.DumpAsync(42, dump, "the silo", logged.Add, Collects(report: ("dotnet-gcdump report took more than three minutes", "")));

        Assert.Null(failure);
        Assert.Equal(2_123_782, HeapDump.Read(dump).TotalBytes);
        Assert.False(File.Exists(Path.ChangeExtension(dump, ".txt")));
        Assert.Contains(logged, line => line.Contains("no report", StringComparison.Ordinal) && line.Contains("more than three minutes", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dump_that_was_taken_has_its_report_saved_beside_it()
    {
        string dump = Path.Combine(_directory, "gateway-3000-state2.gcdump");

        string? failure = await GcDumpTool.DumpAsync(42, dump, "the first gateway", _ => { }, Collects(report: (null, "the report")));

        Assert.Null(failure);
        Assert.Equal("the report", await File.ReadAllTextAsync(Path.ChangeExtension(dump, ".txt")));
    }

    [Fact]
    public async Task A_dump_that_could_not_be_taken_is_a_failure_and_no_report_is_asked_for()
    {
        string dump = Path.Combine(_directory, "silo-run1.gcdump");
        List<string> asked = [];

        string? failure = await GcDumpTool.DumpAsync(42, dump, "the silo", _ => { }, arguments =>
        {
            asked.Add(arguments[0]);
            return Task.FromResult<(string?, string)>(("dotnet-gcdump collect exited with code 1 (no such process)", ""));
        });

        Assert.Equal("dotnet-gcdump collect exited with code 1 (no such process)", failure);
        Assert.Equal("collect", Assert.Single(asked));
    }

    /// <summary>A dotnet-gcdump whose collect writes the sample dump where it is asked to, and whose report answers as given.</summary>
    private static GcDumpTool.Runner Collects((string? Failure, string Output) report) => arguments =>
    {
        if (arguments[0] == "collect")
        {
            File.Copy("heap-sample.gcdump", arguments[arguments.Count - 1]);
            return Task.FromResult<(string?, string)>((null, ""));
        }

        return Task.FromResult(report);
    };
}
