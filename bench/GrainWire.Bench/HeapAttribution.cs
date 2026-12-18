using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace GrainWire.Bench;

/// <summary>Which library owns the bytes of a heap dump, by the namespace each type is declared in.</summary>
public static partial class HeapAttribution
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

    /// <summary>Bytes per bucket, from the text that "dotnet-gcdump report" prints.</summary>
    /// <remarks>
    /// A type line is "bytes of one object, count, type name, [module]"; the line is counted as bytes × count, which is
    /// exact for fixed-size classes and approximate for strings and arrays (see <see cref="TotalOf"/>). Every bucket is
    /// present, with 0 if nothing fell into it.
    /// </remarks>
    public static IReadOnlyDictionary<string, long> Parse(string report)
    {
        Dictionary<string, long> buckets = Buckets.ToDictionary(bucket => bucket, _ => 0L);
        foreach (string line in report.Split('\n'))
        {
            Match match = TypeLine().Match(line);
            if (match.Success)
            {
                long bytes = long.Parse(match.Groups["bytes"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
                long count = long.Parse(match.Groups["count"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
                buckets[BucketOf(match.Groups["type"].Value)] += bytes * count;
            }
        }

        return buckets;
    }

    /// <summary>The objects of one type in a report, over every line of the type (a size class such as "(Bytes &gt; 1K)" is a line of its own).</summary>
    /// <remarks>
    /// Only the objects' own bytes: what they point to, such as their strings, is counted under its own type, since the
    /// report has no sizes of what an object holds. Exact for a fixed-size class, which is what this is for.
    /// </remarks>
    /// <param name="report">The text that "dotnet-gcdump report" prints.</param>
    /// <param name="typeName">The type's full name, as the report prints it.</param>
    /// <returns>How many objects, and their bytes; both 0 when the report has none.</returns>
    public static TypeCount CountOf(string report, string typeName)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(typeName);
        long objects = 0;
        long bytes = 0;
        foreach (string line in report.Split('\n'))
        {
            Match match = TypeLine().Match(line);
            string type = match.Groups["type"].Value;
            if (match.Success && (type == typeName || type.StartsWith(typeName + " (", StringComparison.Ordinal)))
            {
                long size = long.Parse(match.Groups["bytes"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
                long count = long.Parse(match.Groups["count"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture);
                objects += count;
                bytes += size * count;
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

    /// <summary>The heap's own total, from the report's "GC Heap bytes" line; null if there is none.</summary>
    /// <remarks>
    /// For fixed-size classes the first column of a type line is the size of every object of the type, but for strings and
    /// arrays it is the size of one of them (an empty string shows as 22 bytes), so bytes × count does not add up to the
    /// heap. The header does, and the difference between the two is printed beside the buckets.
    /// </remarks>
    public static long? TotalOf(string report)
    {
        Match match = HeapTotalLine().Match(report);
        return match.Success ? long.Parse(match.Groups["bytes"].Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture) : null;
    }

    [GeneratedRegex(@"^\s*(?<bytes>\d[\d,]*)\s+(?<count>\d[\d,]*)\s+(?<type>\S.*?)(?:\s+\[[^\]]*\])?\s*$")]
    private static partial Regex TypeLine();

    [GeneratedRegex(@"^\s*(?<bytes>\d[\d,]*)\s+GC Heap bytes\s*$", RegexOptions.Multiline)]
    private static partial Regex HeapTotalLine();
}

/// <summary>The objects of one type in a heap dump's report.</summary>
/// <param name="Objects">How many there are.</param>
/// <param name="Bytes">Their own bytes, without what they point to.</param>
public readonly record struct TypeCount(long Objects, long Bytes);
