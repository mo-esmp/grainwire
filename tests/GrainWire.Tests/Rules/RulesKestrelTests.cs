using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GrainWire.Rules;
using GrainWire.Rules.Internal;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests.RulesBridge;

/// <summary>
/// The client against a real HTTP server on loopback, with the room type's own handler, for what a fake handler cannot
/// show: what goes over the wire, and connections that stall or never end.
/// </summary>
public sealed class RulesKestrelTests : IAsyncLifetime
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(15);
    private WebApplication _app = null!;
    private Uri _url = null!;
    private int _requests;

    public async Task InitializeAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.MapPost("/rules/decide", DecideAsync);
        await _app.StartAsync();
        // Not null: Kestrel has the feature, and it lists the one address it was given.
        string address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        _url = new Uri(address + "/rules/decide");
    }

    public async Task DisposeAsync() => await _app.DisposeAsync();

    /// <summary>
    /// The service: checks the signature over the bytes it received, then answers as the input's name says.
    /// </summary>
    private async Task DecideAsync(HttpContext context)
    {
        Interlocked.Increment(ref _requests);
        HttpRequest request = context.Request;
        if (request.ContentLength is not { } length)
        {
            context.Response.StatusCode = 411;
            return;
        }

        byte[] body = new byte[length];
        await request.Body.ReadExactlyAsync(body, context.RequestAborted);
        string timestamp = request.Headers["GrainWire-Timestamp"].ToString();
        string signature = request.Headers["GrainWire-Signature"].ToString();
        byte[] signed = [.. Encoding.UTF8.GetBytes(timestamp + "."), .. body];
        string expected = "v1=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(RulesRooms.Secret), signed));
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature))
            || Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - long.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture)) > 300)
        {
            context.Response.StatusCode = 401;
            await context.Response.WriteAsync("bad signature");
            return;
        }

        using JsonDocument document = JsonDocument.Parse(body);
        string name = document.RootElement.GetProperty("input").GetProperty("name").GetString()!;
        switch (name)
        {
            case "stall":
                // The headers and part of the body, then nothing.
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"state\":", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
                await Task.Delay(Timeout.Infinite, context.RequestAborted);
                break;
            case "endless":
                context.Response.ContentType = "application/json";
                byte[] chunk = new byte[8192];
                chunk.AsSpan().Fill((byte)' ');
                while (!context.RequestAborted.IsCancellationRequested)
                {
                    await context.Response.Body.WriteAsync(chunk, context.RequestAborted);
                }

                break;
            default:
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"state\":{\"seen\":" + body.Length + "}}");
                break;
        }
    }

    /// <summary>A client of the server, with the room type's own handler and one connection.</summary>
    /// <param name="timeout">The timeout: short only where a test waits for it, so that a busy machine does not fail the rest.</param>
    private RulesClient Client(double timeout = 10) => new("chess", new RulesOptions
    {
        Url = _url,
        SigningSecret = RulesRooms.Secret,
        Timeout = TimeSpan.FromSeconds(timeout),
        MaxConcurrentCalls = 1,
        MaxDecisionBytes = 64 * 1024,
    }, RulesClient.CreateHandler(new RulesOptions { MaxConcurrentCalls = 1 }), ArrayPool<byte>.Shared, TimeProvider.System);

    private static RulesRequest Request(string name) =>
        new("chess", "r1", DateTimeOffset.UtcNow, """{"board":"rnbqkbnr"}"""u8.ToArray(), null,
            new RulesInput("command") { Player = "alice", Name = name, Data = """{"from":"e2"}"""u8.ToArray() });

    private async Task OkAsync(RulesClient client)
    {
        using RulesDecision decision = await client.DecideAsync(Request("move")).WaitAsync(s_wait);
        Assert.True(decision.State.GetProperty("seen").GetInt32() > 100);
    }

    [Fact]
    public async Task The_service_receives_a_content_length_and_a_signature_it_can_verify_over_what_it_received()
    {
        using RulesClient client = Client();
        await OkAsync(client);
        await OkAsync(client);
        Assert.Equal(2, _requests);
    }

    [Fact]
    public async Task A_body_that_stalls_ends_at_the_timeout_and_the_next_call_still_works()
    {
        using RulesClient client = Client(timeout: 2);
        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request("stall"))).WaitAsync(s_wait);
        Assert.Contains("did not answer within 2 s", failure.Message, StringComparison.Ordinal);
        Assert.IsAssignableFrom<OperationCanceledException>(failure.InnerException);
        await OkAsync(client);
    }

    [Fact]
    public async Task An_endless_body_ends_at_the_bound_and_the_next_call_still_works()
    {
        using RulesClient client = Client();
        RulesServiceException failure = await Assert.ThrowsAsync<RulesServiceException>(() => client.DecideAsync(Request("endless"))).WaitAsync(s_wait);
        Assert.Equal("The rules service of room type 'chess' sent an answer over that size, with no Content-Length, over MaxDecisionBytes (65536).", failure.Message);
        await OkAsync(client);
    }
}
