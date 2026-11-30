using System.Net.Http.Json;

namespace GrainWire.Bench;

/// <summary>
/// What a process has used since it started. Every figure only grows, so what a phase of a workload cost is the
/// difference between two readings.
/// </summary>
/// <param name="CpuMs">Processor time, user and kernel, over all cores.</param>
/// <param name="AllocatedBytes">Bytes allocated on the managed heap.</param>
/// <param name="Collections">Garbage collections of any generation.</param>
/// <param name="Gen2Collections">Of those, the ones that collected generation 2.</param>
/// <param name="PauseMs">Time the garbage collector held the process's threads.</param>
public readonly record struct ProcessCounters(double CpuMs, long AllocatedBytes, int Collections, int Gen2Collections, double PauseMs)
{
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>
    /// Reads this process. Unlike <c>/stats</c> it collects nothing, so reading it does not change what it counts.
    /// </summary>
    public static ProcessCounters Current() => new(
        Environment.CpuUsage.TotalTime.TotalMilliseconds,
        GC.GetTotalAllocatedBytes(precise: false),
        GC.CollectionCount(0),   // a collection of a higher generation collects generation 0 too, so this counts them all
        GC.CollectionCount(2),
        GC.GetTotalPauseDuration().TotalMilliseconds);

    /// <summary>Reads the server process whose <c>/counters</c> is at <paramref name="port"/> on this machine.</summary>
    /// <exception cref="HttpRequestException">The process does not answer.</exception>
    public static async Task<ProcessCounters> ReadAsync(int port) =>
        await s_http.GetFromJsonAsync<ProcessCounters>($"http://127.0.0.1:{port}/counters");

    /// <summary>What was used between the reading <paramref name="before"/> and the reading <paramref name="after"/>.</summary>
    public static ProcessCounters operator -(ProcessCounters after, ProcessCounters before) => new(
        after.CpuMs - before.CpuMs,
        after.AllocatedBytes - before.AllocatedBytes,
        after.Collections - before.Collections,
        after.Gen2Collections - before.Gen2Collections,
        after.PauseMs - before.PauseMs);

    /// <summary>Two processes together.</summary>
    public static ProcessCounters operator +(ProcessCounters a, ProcessCounters b) => new(
        a.CpuMs + b.CpuMs,
        a.AllocatedBytes + b.AllocatedBytes,
        a.Collections + b.Collections,
        a.Gen2Collections + b.Gen2Collections,
        a.PauseMs + b.PauseMs);
}
