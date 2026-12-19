namespace GrainWire.Bench.Tests;

public class HeapAttributionTests
{
    [Theory]
    [InlineData("MQTTnet.Server.Internal.MqttSession", HeapAttribution.MqttNet)]
    [InlineData("MQTTnet.AspNetCore.MqttConnectionContext", HeapAttribution.MqttNet)]
    [InlineData("MqttWire.Server.MqttWireConnection", HeapAttribution.MqttWire)]
    [InlineData("System.IO.Pipelines.Pipe", HeapAttribution.ConnectionsLayer)]
    [InlineData("Microsoft.AspNetCore.Http.Connections.Internal.HttpConnectionContext", HeapAttribution.ConnectionsLayer)]
    [InlineData("Microsoft.AspNetCore.Connections.ConnectionItems", HeapAttribution.ConnectionsLayer)]
    [InlineData("Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http.Http1Connection", HeapAttribution.AspNetCore)]
    [InlineData("System.Net.WebSockets.ManagedWebSocket", HeapAttribution.AspNetCore)]
    [InlineData("System.Net.Sockets.SocketAsyncEventArgs", HeapAttribution.AspNetCore)]
    [InlineData("GrainWire.Server.Internal.GatewayConnection", HeapAttribution.GrainWire)]
    [InlineData("Orleans.Runtime.Messaging.Connection", HeapAttribution.Orleans)]
    [InlineData("System.String", HeapAttribution.Other)]
    [InlineData("System.Byte[] (Bytes > 10K)", HeapAttribution.Other)]
    [InlineData("System.Collections.Concurrent.ConcurrentDictionary<System.String,GrainWire.Server.Internal.GatewayConnection>", HeapAttribution.Other)]
    public void A_type_goes_to_the_bucket_of_its_own_namespace(string typeName, string bucket)
    {
        Assert.Equal(bucket, HeapAttribution.BucketOf(typeName));
    }

    [Fact]
    public void Every_type_is_counted_in_full_under_its_bucket()
    {
        HeapType[] types =
        [
            new("MQTTnet.Server.Internal.MqttSession", 10, 1_520),
            new("MqttWire.Server.MqttWireConnection", 10, 2_000),
            new("System.String", 3_000, 180_000),
            new("System.Byte[] (Bytes > 1K)", 20, 41_000),
            new("GrainWire.Server.Internal.GatewayConnection", 10, 1_200),
            new("GrainWire.Internal.RoomAttachments", 2, 96),
        ];

        IReadOnlyDictionary<string, long> buckets = HeapAttribution.Attribute(types);
        Assert.Equal(1_520, buckets[HeapAttribution.MqttNet]);
        Assert.Equal(2_000, buckets[HeapAttribution.MqttWire]);
        Assert.Equal(1_296, buckets[HeapAttribution.GrainWire]);
        Assert.Equal(221_000, buckets[HeapAttribution.Other]);
        Assert.Equal(0, buckets[HeapAttribution.Orleans]);
        Assert.Equal(HeapAttribution.Buckets.Length, buckets.Count);   // every bucket is present, with 0 if nothing fell into it
    }

    [Fact]
    public void The_buckets_of_a_dump_add_up_to_its_own_total()
    {
        HeapDump dump = HeapDump.Read("heap-sample.gcdump");
        IReadOnlyDictionary<string, long> buckets = HeapAttribution.Attribute(dump.Types);
        Assert.Equal(dump.TotalBytes, buckets.Values.Sum());

        // The sample's strings and byte arrays alone are 336,572 + 31,616 and 1,523,500 + 3,158 bytes, all under "Other".
        Assert.True(buckets[HeapAttribution.Other] >= 336_572 + 31_616 + 1_523_500 + 3_158);
    }

    [Fact]
    public void The_objects_of_one_type_are_counted_with_their_own_bytes_over_every_entry_of_the_type()
    {
        HeapType[] types =
        [
            new("GrainWire.Internal.RoomProblem", 700, 84_000),
            new("GrainWire.Internal.RoomProblem (Bytes > 1K)", 300, 36_000),
            new("GrainWire.Internal.ProblemLog", 10, 560),
            new("GrainWire.Internal.RoomProblem[]", 5, 280),
        ];
        Assert.Equal(new TypeCount(1_000, 120_000), HeapAttribution.CountOf(types, "GrainWire.Internal.RoomProblem"));
        Assert.Equal(new TypeCount(0, 0), HeapAttribution.CountOf(types, "GrainWire.Internal.Missing"));
    }

    [Fact]
    public void The_strings_of_a_dump_are_counted_at_their_own_sizes()
    {
        // The report's lines give the sample's strings 22 × 2,241 + 31,616 = 80,918 bytes: one size per line, times the count.
        HeapDump dump = HeapDump.Read("heap-sample.gcdump");
        TypeCount strings = HeapAttribution.CountOf(dump.Types, "System.String");
        Assert.Equal(336_572 + 31_616, strings.Bytes);
    }

    [Fact]
    public void An_upper_bound_of_the_problems_bytes_counts_every_character_and_a_strings_header_for_every_string_field()
    {
        // 1,000 problems of 104 bytes each; at most 4,000 characters of 2 bytes in 8 strings, each with 28 bytes of header,
        // length, terminator and padding.
        Assert.Equal(104_000 + (1_000 * ((2 * 4_000) + (8 * 28))), HeapAttribution.UpperBound(new TypeCount(1_000, 104_000), stringFields: 8, maxCharacters: 4_000));
        Assert.Equal(0, HeapAttribution.UpperBound(new TypeCount(0, 0), stringFields: 8, maxCharacters: 4_000));
    }

    [Fact]
    public void The_shape_of_a_problem_is_read_from_the_silos_own_type()
    {
        // GrainWire.Internal.RoomProblem: the room type and id, the incarnation, the name, the player, the exception's
        // type, its message and its stack trace, in RoomProblem.MaxCharacters characters together.
        Assert.Equal((8, 4_000), HeapAttribution.ProblemShape());
    }
}
