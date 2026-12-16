using System.Net;
using System.Net.Sockets;
using MQTTnet;
using MQTTnet.Formatter;

namespace GrainWire.Bench.Tests;

public class BenchClientAbortTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Aborting_a_link_sends_no_DISCONNECT()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<List<byte>> server = ServeOneConnectionAsync(listener);

        using IMqttClient client = new MqttClientFactory().CreateMqttClient();
        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", port)
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId("abort-test")
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(60))
            .Build();
        await client.ConnectAsync(options).WaitAsync(s_limit);

        await BenchClient.AbortLinkAsync(client).WaitAsync(s_limit);

        List<byte> afterConnect = await server.WaitAsync(s_limit);
        Assert.DoesNotContain((byte)0xE0, FirstBytesOfPackets(afterConnect));
    }

    /// <summary>Accepts one connection, answers its CONNECT, and returns every byte the client sends after it.</summary>
    private static async Task<List<byte>> ServeOneConnectionAsync(TcpListener listener)
    {
        using TcpClient connection = await listener.AcceptTcpClientAsync();
        NetworkStream stream = connection.GetStream();
        await ReadPacketAsync(stream);   // CONNECT
        await stream.WriteAsync(new byte[] { 0x20, 0x03, 0x00, 0x00, 0x00 });   // CONNACK: success, no properties
        List<byte> rest = [];
        byte[] buffer = new byte[256];
        try
        {
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                rest.AddRange(buffer.AsSpan(0, read).ToArray());
            }
        }
        catch (IOException)
        {
            // A reset is how an aborted link may end.
        }

        return rest;
    }

    private static async Task ReadPacketAsync(NetworkStream stream)
    {
        byte[] one = new byte[1];
        await stream.ReadExactlyAsync(one);
        int length = 0, shift = 0;
        do
        {
            await stream.ReadExactlyAsync(one);
            length |= (one[0] & 0x7F) << shift;
            shift += 7;
        }
        while ((one[0] & 0x80) != 0);
        await stream.ReadExactlyAsync(new byte[length]);
    }

    /// <summary>The first byte of every whole packet in <paramref name="bytes"/>: its type and flags.</summary>
    private static List<byte> FirstBytesOfPackets(List<byte> bytes)
    {
        List<byte> firsts = [];
        int i = 0;
        while (i < bytes.Count)
        {
            firsts.Add(bytes[i++]);
            int length = 0, shift = 0;
            while (i < bytes.Count)
            {
                byte b = bytes[i++];
                length |= (b & 0x7F) << shift;
                shift += 7;
                if ((b & 0x80) == 0)
                {
                    break;
                }
            }

            i += length;
        }

        return firsts;
    }
}
