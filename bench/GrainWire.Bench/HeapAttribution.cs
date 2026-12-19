using System.Reflection;

namespace GrainWire.Bench;

/// <summary>Which library owns the bytes of a heap dump, by the namespace each type is declared in.</summary>
public static class HeapAttribution
{
    public const string MqttNet = "MQTTnet";
    public const string MqttWire = "MqttWire";
    public const string ConnectionsLayer = "ASP.NET Core Connections layer and pipes";
    public const string AspNetCore = "Kestrel, ASP.NET Core, WebSocket, sockets";
    public const string GrainWire = "GrainWire";
    public const string Orleans = "Orleans";
    public const string Other = "Other (strings, arrays, runtime, tasks)";

    /// <summary>The buckets in the order a report lists them.</summary>
    public static readonly string[] Buckets = [MqttNet, MqttWire, ConnectionsLayer, AspNetCore, GrainWire, Orleans, Other];

    // In this order: the Connections layer is part of Microsoft.AspNetCore, so it is tested first.
    private static readonly (string Prefix, string Bucket)[] s_prefixes =
    [
        ("MQTTnet.", MqttNet),
        ("MqttWire.", MqttWire),
        ("System.IO.Pipelines.", ConnectionsLayer),
        ("Microsoft.AspNetCore.Connections.", ConnectionsLayer),
        ("Microsoft.AspNetCore.Http.Connections.", ConnectionsLayer),
        ("Microsoft.AspNetCore.", AspNetCore),
        ("Microsoft.Extensions.", AspNetCore),
        ("System.Net.", AspNetCore),
        ("GrainWire.", GrainWire),
        ("Orleans.", Orleans),
    ];

    /// <summary>
    /// Decides by the start of the type name only, so a generic collection of GrainWire objects counts as the collection
    /// ("Other") and not as GrainWire.
    /// </summary>
    public static string BucketOf(string typeName)
    {
        foreach ((string prefix, string bucket) in s_prefixes)
        {
            if (typeName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return bucket;
            }
        }

        return Other;
    }

    /// <summary>Bytes per bucket: each type's bytes in full under the bucket of its name.</summary>
    /// <remarks>Every bucket is present, with 0 if nothing fell into it, and the buckets add up to the types' bytes.</remarks>
    public static IReadOnlyDictionary<string, long> Attribute(IEnumerable<HeapType> types)
    {
        ArgumentNullException.ThrowIfNull(types);
        Dictionary<string, long> buckets = Buckets.ToDictionary(bucket => bucket, _ => 0L);
        foreach (HeapType type in types)
        {
            buckets[BucketOf(type.Name)] += type.Bytes;
        }

        return buckets;
    }

    /// <summary>The objects of one type in a heap dump, over every entry of the type (a size class such as "(Bytes &gt; 1K)" is an entry of its own).</summary>
    /// <remarks>
    /// Only the objects' own bytes: what they point to, such as their strings, is counted under its own type.
    /// </remarks>
    /// <param name="types">The dump's types, as <see cref="HeapDump.Types"/> lists them.</param>
    /// <param name="typeName">The type's full name, as the dump names it.</param>
    /// <returns>How many objects, and their bytes; both 0 when the dump has none.</returns>
    public static TypeCount CountOf(IEnumerable<HeapType> types, string typeName)
    {
        ArgumentNullException.ThrowIfNull(types);
        ArgumentNullException.ThrowIfNull(typeName);
        string sizeClass = typeName + " (";
        long objects = 0;
        long bytes = 0;
        foreach (HeapType type in types)
        {
            if (type.Name == typeName || type.Name.StartsWith(sizeClass, StringComparison.Ordinal))
            {
                objects += type.Objects;
                bytes += type.Bytes;
            }
        }

        return new TypeCount(objects, bytes);
    }

    /// <summary>
    /// The bytes a string takes beyond its characters, at most, on a 64-bit runtime: the object's header and type (16),
    /// its length (4), the terminating character (2), and up to 6 bytes of padding to a multiple of 8.
    /// </summary>
    public const int StringOverhead = 28;

    /// <summary>
    /// An upper bound of the bytes of the problems in a dump: their own bytes, and for each, every character it may hold
    /// at 2 bytes and a string's <see cref="StringOverhead"/> for every string field. Strings that problems share, and
    /// fields that are null or shorter, make the true figure smaller. The log's own list and per-room counts are not in it.
    /// </summary>
    /// <param name="problems">The problems counted in the dump, with their own bytes.</param>
    /// <param name="stringFields">The string fields of one problem.</param>
    /// <param name="maxCharacters">The most characters one problem holds in all its strings together.</param>
    public static long UpperBound(TypeCount problems, int stringFields, int maxCharacters) =>
        problems.Bytes + (problems.Objects * ((2L * maxCharacters) + ((long)stringFields * StringOverhead)));

    /// <summary>
    /// The shape of the silo's problems, read from <c>GrainWire.Internal.RoomProblem</c> itself: its string properties,
    /// and its constant <c>MaxCharacters</c>. Null when this version of GrainWire has no such type. By name, so that the
    /// benchmark builds against versions without it.
    /// </summary>
    public static (int StringFields, int MaxCharacters)? ProblemShape()
    {
        Type? problem = typeof(RoomGrain<>).Assembly.GetType("GrainWire.Internal.RoomProblem");
        object? max = problem?.GetField("MaxCharacters", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue();
        if (problem is null || max is not int maxCharacters)
        {
            return null;
        }

        int strings = problem.GetProperties(BindingFlags.Public | BindingFlags.Instance).Count(property => property.PropertyType == typeof(string));
        return (strings, maxCharacters);
    }
}

/// <summary>The objects of one type in a heap dump.</summary>
/// <param name="Objects">How many there are.</param>
/// <param name="Bytes">Their own bytes, without what they point to.</param>
public readonly record struct TypeCount(long Objects, long Bytes);
