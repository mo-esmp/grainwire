using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using GrainWire;
using GrainWire.Server;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;

// A real GrainWire server for the TypeScript client's integration tests and for manual experiments.
// It hosts the test rooms and adds HTTP endpoints that inject faults (lost messages, dropped connections,
// failing storage). A token "expires-in-ms:N" expires N milliseconds after the client connects with it
// (ExpiringAuthenticator), and the connection is closed at most 200 ms after that. Never deploy this.
//
//   dotnet run -f net11.0 --project tests/GrainWire.TestHost -- --port 5080
//
// With "--until-input-ends" it stops when its standard input ends, as it does when the program that started it is gone.

int port = 5080;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--port")
    {
        port = int.Parse(args[i + 1]);
    }
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, EnvironmentName = Environments.Development });
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.UseOrleans(silo =>
{
    silo.UseLocalhostClustering(FreePort(), FreePort(), null, "gw-testhost-" + port, "gw-testhost-" + port);
    TestSilo.Configure(silo);

    // Notices for users with nothing open are kept, with room for a few large ones. "$user" is the channel's room type.
    silo.Services.Configure<RoomOptions>("$user", o =>
    {
        o.StorageProvider = TestSilo.Storage;
        o.History.MaxBytes = 256 * 1024;
    });
});
builder.Services.AddGrainWireGateway(options =>
{
    options.LeaseRenewInterval = TimeSpan.FromMilliseconds(300);
    options.CommandsPerSecond = 10_000;
    options.CommandBurst = 10_000;
    options.RoomCreationsPerMinute = 1_000_000;
    options.MaxConnectionsPerPlayer = 1000;
    options.ExpirySpread = TimeSpan.FromMilliseconds(200);
    options.UserChannels = true;
    options.MessagePack = true;
});
builder.Services.AddSingleton<IConnectionAuthenticator, ExpiringAuthenticator>();

WebApplication app = builder.Build();
app.MapGrainWire();

// How many upcoming messages of a given type to drop for a client: "clientId|type" -> remaining.
ConcurrentDictionary<string, int> drops = new();
app.Services.GetRequiredService<Gateway>().OutboundFilter = (clientId, payload) =>
{
    if (drops.IsEmpty)
    {
        return true;
    }

    string text = OutboundText.Of(payload);
    foreach (string key in drops.Keys)
    {
        int separator = key.IndexOf('|');
        if (key[..separator] != clientId || !text.Contains($"\"t\":\"{key[(separator + 1)..]}\"", StringComparison.Ordinal))
        {
            continue;
        }

        while (drops.TryGetValue(key, out int remaining) && remaining > 0)
        {
            if (drops.TryUpdate(key, remaining - 1, remaining))
            {
                return false;
            }
        }
    }

    return true;
};

app.MapGet("/health", () => "ok");

// Drop the next {count} messages of envelope type {type} (for example "changed" or "$reply") sent to {clientId}.
app.MapPost("/control/drop", (string clientId, string type, int count) =>
{
    drops[$"{clientId}|{type}"] = count;
    return Results.Ok();
});

// Cut a client's connection from the server side, like a network failure.
app.MapPost("/control/disconnect", (string clientId, Gateway gateway) =>
{
    gateway.Disconnect(clientId);
    return Results.Ok();
});

// Make saving fail for a persistent room (by room id).
app.MapPost("/control/fail-writes", (string roomId, bool on) =>
{
    if (on)
    {
        SharedTestStorage.FailWrites[roomId] = true;
    }
    else
    {
        SharedTestStorage.FailWrites.TryRemove(roomId, out _);
    }

    return Results.Ok();
});

// Send a notice to a player's user channel, as server code does: {"game": game, "pad": "xx…"} with pad characters, kept
// when keep is true.
app.MapPost("/control/notify", async (string player, string name, string game, bool keep, IRoomCommands rooms, int pad = 0) =>
    Results.Text((await rooms.SendToUserAsync(new PlayerId(player), name, new { game, pad = new string('x', pad) }, keep)).ToString()));

if (args.Contains("--until-input-ends"))
{
    _ = Task.Run(() =>
    {
        while (Console.In.Read() >= 0)
        {
        }

        app.Lifetime.StopApplication();
    });
}

await app.RunAsync();

static int FreePort()
{
    TcpListener listener = new(IPAddress.Loopback, 0);
    listener.Start();
    int free = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return free;
}
