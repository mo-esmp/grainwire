using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using GrainWire.Server;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebSockets;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;

namespace GrainWire.Tests;

/// <summary>
/// An authenticator reads the WebSocket request (its cookie, its headers, its user) while it runs, and cannot
/// read it afterwards. Real MQTT clients over WebSockets against one silo with a gateway.
/// </summary>
public sealed class AuthenticatorHttpContextTests(RequestAuthFixture fixture) : IClassFixture<RequestAuthFixture>
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(30);

    private string Url => fixture.Node.MqttUrl;

    private static Action<MqttClientOptionsBuilder> WithHeaders(string url, params (string Name, string Value)[] headers) =>
        options => options.WithWebSocketServer(o => o.WithUri(url).WithRequestHeaders(headers.ToDictionary(h => h.Name, h => h.Value)));

    private static string PlayerOf(TestClient client) =>
        Encoding.UTF8.GetString(client.ConnectResult.UserProperties.Single(p => p.Name == "gw-player").ValueBuffer.Span);

    /// <summary>Signs in over HTTP, as a browser app does, and returns the value of the Cookie header to send.</summary>
    private async Task<string> SignInAsync(string player)
    {
        Uri server = new($"http://127.0.0.1:{fixture.Node.HttpPort}");
        using HttpClientHandler handler = new() { CookieContainer = new CookieContainer() };
        using HttpClient http = new(handler) { BaseAddress = server, Timeout = s_bound };
        using HttpResponseMessage response = await http.GetAsync($"/sign-in/{player}");
        response.EnsureSuccessStatusCode();
        return handler.CookieContainer.GetCookieHeader(server);
    }

    private static async Task UntilTakenAwayAsync(ConnectionAuthContext context)
    {
        DateTime deadline = DateTime.UtcNow + s_bound;
        while (true)
        {
            try
            {
                _ = context.HttpContext;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the HTTP context to be taken away.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task A_client_that_signed_in_with_a_cookie_is_the_player_the_cookie_names()
    {
        string cookie = await SignInAsync("alice");

        // The MQTT user name and password say nothing the authenticator uses.
        await using TestClient client = await TestClient.ConnectAsync(Url, "someone-else", configure: WithHeaders(Url, ("Cookie", cookie)));

        Assert.Equal("alice", PlayerOf(client));
    }

    [Fact]
    public async Task An_authenticator_reads_a_header_of_the_websocket_request()
    {
        await using TestClient client = await TestClient.ConnectAsync(Url, "someone-else", configure: WithHeaders(Url, (RequestAuthenticator.PlayerHeader, "bob")));

        Assert.Equal("bob", PlayerOf(client));
    }

    [Fact]
    public async Task A_connection_that_the_request_does_not_identify_is_refused()
    {
        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(Url, "mallory"));

        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, refused.Code);
        Assert.Contains("Sign in first.", refused.Message);
    }

    [Fact]
    public async Task The_http_context_is_taken_away_when_the_authenticator_returns()
    {
        string accepted = TestClient.NewClientId();
        await using TestClient client = await TestClient.ConnectAsync(Url, "x", accepted, WithHeaders(Url, (RequestAuthenticator.PlayerHeader, "carol")));
        Assert.Throws<InvalidOperationException>(() => fixture.Authenticator.Kept(accepted).HttpContext);

        string refused = TestClient.NewClientId();
        await Assert.ThrowsAsync<ConnectRefusedException>(() => TestClient.ConnectAsync(Url, "x", refused));
        Assert.Throws<InvalidOperationException>(() => fixture.Authenticator.Kept(refused).HttpContext);
    }

    [Fact]
    public async Task The_http_context_is_taken_away_when_the_authenticator_throws()
    {
        string clientId = TestClient.NewClientId();

        ConnectRefusedException refused = await Assert.ThrowsAsync<ConnectRefusedException>(() =>
            TestClient.ConnectAsync(Url, "x", clientId, WithHeaders(Url, (RequestAuthenticator.ThrowHeader, "1"))));

        Assert.Equal(MqttClientConnectResultCode.ServerUnavailable, refused.Code);
        Assert.Throws<InvalidOperationException>(() => fixture.Authenticator.Kept(clientId).HttpContext);
    }

    [Fact]
    public async Task The_http_context_is_taken_away_when_the_client_leaves_while_the_authenticator_waits()
    {
        string clientId = TestClient.NewClientId();

        // The authenticator waits until its token is cancelled; the client gives up after a second.
        await Assert.ThrowsAnyAsync<Exception>(() => TestClient.ConnectAsync(Url, "x", clientId, options =>
        {
            WithHeaders(Url, (RequestAuthenticator.WaitHeader, "1"))(options);
            options.WithTimeout(TimeSpan.FromSeconds(1));
        }));

        await UntilTakenAwayAsync(fixture.Authenticator.Kept(clientId));
    }

    [Fact]
    public async Task The_http_context_is_taken_away_when_the_client_leaves_although_the_authenticator_goes_on()
    {
        string clientId = TestClient.NewClientId();
        HeldCall held = fixture.Authenticator.Hold(clientId);
        try
        {
            // The authenticator awaits work that does not take its token; the client gives up after a second.
            await Assert.ThrowsAnyAsync<Exception>(() =>
                TestClient.ConnectAsync(Url, "x", clientId, options => options.WithTimeout(TimeSpan.FromSeconds(1))));
            await held.Entered.WaitAsync(s_bound);

            // The gateway no longer waits and the request ends, while the authenticator has not returned.
            await UntilTakenAwayAsync(fixture.Authenticator.Kept(clientId));
            Assert.False(held.ContextRefusedAfterwards.IsCompleted);
        }
        finally
        {
            held.Release();
        }

        // When it goes on at last, the authenticator cannot read the request either.
        Assert.True(await held.ContextRefusedAfterwards.WaitAsync(s_bound));
    }

    // Another site, and the allowed one written in ways a browser does not send it: the whole value is compared.
    [Theory]
    [InlineData("https://evil.example")]
    [InlineData("http://app.example")]
    [InlineData("https://app.example:8443")]
    [InlineData("https://app.example/")]
    public async Task A_websocket_request_from_another_origin_is_refused_before_the_authenticator_is_asked(string origin)
    {
        int calls = fixture.Authenticator.Calls;
        using ClientWebSocket socket = new();
        socket.Options.AddSubProtocol("mqtt");
        socket.Options.SetRequestHeader("Origin", origin);
        socket.Options.CollectHttpResponseDetails = true;
        using CancellationTokenSource timeout = new(s_bound);

        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri(Url), timeout.Token));

        Assert.Equal(HttpStatusCode.Forbidden, socket.HttpStatusCode);
        Assert.Equal(calls, fixture.Authenticator.Calls);
    }

    [Fact]
    public async Task A_websocket_request_from_the_allowed_origin_or_with_no_origin_connects()
    {
        await using TestClient sameOrigin = await TestClient.ConnectAsync(Url, "x", configure:
            WithHeaders(Url, ("Origin", RequestAuthFixture.AllowedOrigin), (RequestAuthenticator.PlayerHeader, "dave")));
        Assert.Equal("dave", PlayerOf(sameOrigin));

        // A request without an Origin is let through: the origin check is not what authenticates. The
        // authenticator still decides, here from the header and in the cookie test from the signed cookie.
        await using TestClient noOrigin = await TestClient.ConnectAsync(Url, "x", configure: WithHeaders(Url, (RequestAuthenticator.PlayerHeader, "erin")));
        Assert.Equal("erin", PlayerOf(noOrigin));
    }
}

/// <summary>
/// One silo with a gateway whose host signs users in with a cookie, allows one origin for WebSocket requests, and
/// authenticates connections from the WebSocket request, as docs/security.md describes.
/// </summary>
public sealed class RequestAuthFixture : IAsyncLifetime
{
    public const string AllowedOrigin = "https://app.example";

    // Set in InitializeAsync, which xUnit awaits before any test of the class runs.
    public TestNode Node { get; private set; } = null!;

    public RequestAuthenticator Authenticator { get; } = new();

    public async Task InitializeAsync()
    {
        Node = await TestNode.StartSiloWithGateway(
            new TestClusterInfo(),
            primary: true,
            services: services =>
            {
                services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
                services.AddWebSockets(options => options.AllowedOrigins.Add(AllowedOrigin));
                services.AddSingleton<IConnectionAuthenticator>(Authenticator);
            },
            app: app => app.MapGet("/sign-in/{player}", (string player, HttpContext http) =>
            {
                ClaimsIdentity identity = new([new Claim(ClaimTypes.NameIdentifier, player)], CookieAuthenticationDefaults.AuthenticationScheme);
                return http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            }));
    }

    public async Task DisposeAsync() => await Node.DisposeAsync();
}

/// <summary>
/// Takes the player from the WebSocket request: from the signed-in user, or else from a header. It keeps every
/// context it was given, as an authenticator must not, so that a test can read one afterwards.
/// </summary>
public sealed class RequestAuthenticator : IConnectionAuthenticator
{
    public const string PlayerHeader = "X-Test-Player";
    public const string ThrowHeader = "X-Test-Throw";
    public const string WaitHeader = "X-Test-Wait";

    private readonly ConcurrentDictionary<string, ConnectionAuthContext> _kept = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, HeldCall> _held = new(StringComparer.Ordinal);
    private int _calls;

    /// <summary>
    /// Makes the authenticator hold the connect of this client id until the test lets it go, whatever happens to
    /// the call's token meanwhile.
    /// </summary>
    public HeldCall Hold(string clientId)
    {
        HeldCall held = new();
        _held[clientId] = held;
        return held;
    }

    /// <summary>How often the gateway has asked.</summary>
    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The context of the last connect with this client id.</summary>
    public ConnectionAuthContext Kept(string clientId) => _kept[clientId];

    public async ValueTask<AuthenticationResult> AuthenticateAsync(ConnectionAuthContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _calls);
        _kept[context.ClientId] = context;
        HttpContext http = context.HttpContext;
        if (_held.TryGetValue(context.ClientId, out HeldCall? held))
        {
            return await held.RunAsync(context);
        }

        if (http.Request.Headers.ContainsKey(ThrowHeader))
        {
            throw new InvalidOperationException("The test asked the authenticator to fail.");
        }

        if (http.Request.Headers.ContainsKey(WaitHeader))
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        if (http.User.Identity is { IsAuthenticated: true } && http.User.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } signedIn)
        {
            return AuthenticationResult.Success(new PlayerId(signedIn));
        }

        string? player = http.Request.Headers[PlayerHeader];
        return player is { Length: > 0 }
            ? AuthenticationResult.Success(new PlayerId(player))
            : AuthenticationResult.Fail("Sign in first.");
    }
}

/// <summary>
/// One call of the <see cref="RequestAuthenticator"/> that waits for the test and not for its token, as an
/// authenticator does that awaits work it cannot cancel.
/// </summary>
public sealed class HeldCall
{
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _refusedAfterwards = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes when the authenticator has been asked and waits.</summary>
    public Task Entered => _entered.Task;

    /// <summary>
    /// Completes when the authenticator has gone on after <see cref="Release"/>: whether the HTTP context refused
    /// to be read then.
    /// </summary>
    public Task<bool> ContextRefusedAfterwards => _refusedAfterwards.Task;

    /// <summary>Lets the authenticator go on.</summary>
    public void Release() => _released.TrySetResult();

    internal async ValueTask<AuthenticationResult> RunAsync(ConnectionAuthContext context)
    {
        _entered.TrySetResult();

        // Not bounded here and not cancelled: the test that holds the call lets it go in a finally.
        await _released.Task;
        try
        {
            _ = context.HttpContext;
            _refusedAfterwards.TrySetResult(false);
        }
        catch (InvalidOperationException)
        {
            _refusedAfterwards.TrySetResult(true);
        }

        return AuthenticationResult.Fail("The test held this call.");
    }
}
