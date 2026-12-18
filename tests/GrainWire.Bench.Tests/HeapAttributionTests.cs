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
}
