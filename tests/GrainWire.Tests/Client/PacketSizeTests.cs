using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using GrainWire.Client;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests.Client;

/// <summary>
/// What the .NET client does with a packet that is too large, from a server that does not keep to the limit it was told.
/// MqttWire's server does keep to it, so the server here writes its packets byte by byte.
/// </summary>
public sealed class PacketSizeTests : IAsyncDisposable
{
    private const int Largest = 4_096;
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);
    private readonly WebApplication _app;
    private readonly Uri _url;

    /// <summary>The connections that are ready for a message, in the order they were made.</summary>
    private readonly Channel<Connection> _connections = Channel.CreateUnbounded<Connection>();

    public PacketSizeTests()
    {
        int port = Ports.Next();
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        _app = builder.Build();
        _app.UseWebSockets();
        _app.Map("/mqtt", Serve);
        _url = new Uri($"ws://127.0.0.1:{port}/mqtt");
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Theory]
    [InlineData("in one message", 8_192)]
    [InlineData("its length alone", 5)]
    public async Task C42_A_packet_of_the_largest_size_is_taken_and_a_larger_one_ends_the_connection(string sent, int bytes)
    {
        await _app.StartAsync();
        ConcurrentQueue<ConnectionState> states = new();
        await using GrainWireClient client = await GrainWireClient.ConnectAsync(new GrainWireClientOptions
        {
            Url = _url,
            Username = "alice",
            MaxIncomingMessageBytes = Largest,
            ReconnectDelay = TimeSpan.FromMilliseconds(50),
        });
        client.StateChanged += states.Enqueue;
        Connection first = await Next(_connections);

        // The client acknowledges the message, so it has read it.
        await first.Send(Publish(client.ClientId, Largest));
        byte[] acknowledgement = await Next(first.Packets);
        Assert.Equal<byte>([0x40, 2, 0, 1], acknowledgement[..4]);
        Assert.Empty(states);

        await first.Send(Publish(client.ClientId, 8_192)[..bytes]);
        await first.Ended.WaitAsync(s_patience);
        await Next(_connections);
        Assert.True(states.TryDequeue(out ConnectionState state), $"The connection did not end when the packet came {sent}.");
        Assert.Equal(ConnectionState.Reconnecting, state);
    }

    /// <summary>A PUBLISH to the client's inbox with the packet id 1 at QoS 1, of <paramref name="size"/> bytes in all.</summary>
    private static byte[] Publish(string clientId, int size)
    {
        byte[] topic = Encoding.UTF8.GetBytes($"clients/{clientId}/inbox");
        byte[] packet = new byte[size];
        int body = size - 3;
        byte[] start = [0x32, (byte)(body % 128 | 128), (byte)(body / 128), 0, (byte)topic.Length, .. topic, 0, 1, 0];
        start.CopyTo(packet, 0);
        return packet;
    }

    private static async Task<T> Next<T>(Channel<T> channel)
    {
        using CancellationTokenSource timeout = new(s_patience);
        return await channel.Reader.ReadAsync(timeout.Token);
    }

    /// <summary>Accepts the login and the subscription, and then keeps what the client sends for the test.</summary>
    private async Task Serve(HttpContext context)
    {
        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync("mqtt");
        Connection connection = new(socket);
        try
        {
            byte[] buffer = new byte[1_024];
            while (await socket.ReceiveAsync(buffer, context.RequestAborted) is { MessageType: WebSocketMessageType.Binary, Count: int count })
            {
                switch (buffer[0])
                {
                    case 0x10:
                        await connection.Send([0x20, 3, 0, 0, 0]);
                        break;
                    case 0x82:
                        await connection.Send([0x90, 4, buffer[2], buffer[3], 0, 0]);
                        _connections.Writer.TryWrite(connection);
                        break;
                    default:
                        connection.Packets.Writer.TryWrite(buffer[..count]);
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException)
        {
            // The client ended the connection without a goodbye.
        }
        finally
        {
            connection.HasEnded.TrySetResult();
        }
    }

    private sealed class Connection(WebSocket socket)
    {
        /// <summary>What the client sent after its subscription.</summary>
        public Channel<byte[]> Packets { get; } = Channel.CreateUnbounded<byte[]>();

        public TaskCompletionSource HasEnded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Ended => HasEnded.Task;

        public Task Send(byte[] bytes) => socket.SendAsync(bytes, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
    }
}
