using System.Diagnostics;
using System.Globalization;

namespace GrainWire.Bench;

/// <summary>Takes heap dumps with dotnet-gcdump, which must be installed, and saves each one's report beside it.</summary>
public static class GcDumpTool
{
    /// <summary>Runs dotnet-gcdump with the arguments given.</summary>
    /// <returns>What failed, or null; and what the tool printed, empty when it failed.</returns>
    public delegate Task<(string? Failure, string Output)> Runner(IReadOnlyList<string> arguments);

    /// <summary>
    /// Takes a heap dump of a process to <paramref name="dump"/>, and saves its report beside it with the extension .txt,
    /// for reading by eye: what the benchmark counts it reads from the dump itself, since the report's sizes of strings
    /// and arrays are those of one object each.
    /// </summary>
    /// <remarks>
    /// A report that fails is logged as a warning and does not fail the dump, which is whole without it. A failure never
    /// stops the run: the benchmark then says there is no dump.
    /// </remarks>
    /// <param name="pid">The process to dump.</param>
    /// <param name="dump">The file to write; it and its report are deleted first.</param>
    /// <param name="who">The process, as the log names it.</param>
    /// <param name="log">Where to log the dump, and a report that failed.</param>
    /// <param name="run">How to run dotnet-gcdump; by default, as a process that may take three minutes.</param>
    /// <returns>Why no dump was taken, or null when it was.</returns>
    public static async Task<string?> DumpAsync(int pid, string dump, string who, Action<string> log, Runner? run = null)
    {
        ArgumentNullException.ThrowIfNull(dump);
        ArgumentNullException.ThrowIfNull(log);
        run ??= RunAsync;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dump))!);   // a full path always has a directory
        string text = Path.ChangeExtension(dump, ".txt");
        File.Delete(dump);
        File.Delete(text);

        Stopwatch watch = Stopwatch.StartNew();
        (string? failure, _) = await run(["collect", "-p", pid.ToString(CultureInfo.InvariantCulture), "-o", dump]);
        if (failure is not null)
        {
            return failure;
        }

        (string? reportFailure, string report) = await run(["report", dump]);
        if (reportFailure is not null)
        {
            log($"- Heap dump of {who} in {watch.Elapsed.TotalSeconds:F1} s: {dump}; no report beside it ({reportFailure})");
            return null;
        }

        await File.WriteAllTextAsync(text, report);
        log($"- Heap dump of {who} in {watch.Elapsed.TotalSeconds:F1} s: {dump}");
        return null;
    }

    private static async Task<(string? Failure, string Output)> RunAsync(IReadOnlyList<string> arguments)
    {
        ProcessStartInfo start = new("dotnet-gcdump") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        string what = $"dotnet-gcdump {arguments[0]}";
        Process process;
        try
        {
            process = Process.Start(start)!;   // never null for an executable started without the shell
        }
        catch (Exception e)
        {
            return ($"{what} could not be started ({e.Message})", "");
        }

        using (process)
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource limit = new(TimeSpan.FromMinutes(3));
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return ($"{what} took more than three minutes", "");
            }

            return process.ExitCode == 0
                ? (null, await output)
                : ($"{what} exited with code {process.ExitCode} ({(await error).Trim()})", "");
        }
    }
}
