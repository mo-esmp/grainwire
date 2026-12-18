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
}
