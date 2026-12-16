using System.Collections.Concurrent;
using System.Net.Http.Json;
using GrainWire.Protocol;

namespace GrainWire.Bench;

/// <summary>
/// Counts the calls to rooms (<see cref="IRoomGrain"/>) a silo receives, by method, and changes nothing about them.
/// Only <c>drops</c> starts a silo with it, so that the other workloads measure what they always did.
/// </summary>
public sealed class GrainCallCounter : IIncomingGrainCallFilter
{
    private readonly ConcurrentDictionary<string, long> _calls = new();

    /// <inheritdoc/>
    public async Task Invoke(IIncomingGrainCallContext context)
    {
        Count(context.InterfaceMethod.DeclaringType, context.MethodName);
        await context.Invoke();
    }

    /// <summary>Counts one call to <paramref name="method"/> of <paramref name="interfaceType"/> if it is a room's.</summary>
    public void Count(Type? interfaceType, string method)
    {
        if (interfaceType == typeof(IRoomGrain))
        {
            _calls.AddOrUpdate(method, 1, (_, count) => count + 1);
        }
    }

    /// <summary>The calls counted since the silo started, by method; every count only grows.</summary>
    public IReadOnlyDictionary<string, long> Read() => new Dictionary<string, long>(_calls);
}

/// <summary>A reading of a silo's <see cref="GrainCallCounter"/>, or the difference between two.</summary>
/// <param name="ByMethod">Calls by the room grain's method name.</param>
public sealed record GrainCalls(IReadOnlyDictionary<string, long> ByMethod)
{
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(60) };

    /// <summary>The calls to <paramref name="method"/>; 0 for a method never called.</summary>
    public long this[string method] => ByMethod.TryGetValue(method, out long count) ? count : 0;

    /// <summary>The calls to every method.</summary>
    public long Total => ByMethod.Values.Sum();

    /// <summary>Reads the silo whose <c>/grain-calls</c> is at <paramref name="port"/> on this machine.</summary>
    /// <exception cref="HttpRequestException">The silo does not answer, or counts no calls.</exception>
    public static async Task<GrainCalls> ReadAsync(int port) =>
        new(await s_http.GetFromJsonAsync<Dictionary<string, long>>($"http://127.0.0.1:{port}/grain-calls") ?? []);

    /// <summary>The calls made between the reading <paramref name="before"/> and the reading <paramref name="after"/>.</summary>
    public static GrainCalls operator -(GrainCalls after, GrainCalls before) =>
        new(after.ByMethod.Keys.Union(before.ByMethod.Keys).ToDictionary(method => method, method => after[method] - before[method]));
}
