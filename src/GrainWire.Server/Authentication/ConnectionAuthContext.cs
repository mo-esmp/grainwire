using System.Net;
using Microsoft.AspNetCore.Http;

namespace GrainWire.Server;

/// <summary>
/// What an authenticator is given about a connecting client: what the client sent in its MQTT CONNECT, and the
/// WebSocket request the connection was made with.
/// </summary>
public sealed class ConnectionAuthContext
{
    // Volatile, so that a thread the authenticator handed this object to sees that the context is gone.
    private volatile HttpContext? _httpContext;

    /// <summary>The MQTT client id.</summary>
    public required string ClientId { get; init; }

    /// <summary>The MQTT user name.</summary>
    public string? UserName { get; init; }

    /// <summary>The MQTT password field: normally the access token.</summary>
    public string? Token { get; init; }

    /// <summary>The address the connection comes from, as this server sees it.</summary>
    public EndPoint? RemoteEndPoint { get; init; }

    /// <summary>Whether the connection to this server is encrypted (<c>wss://</c>).</summary>
    public bool IsSecureConnection { get; init; }

    /// <summary>
    /// The HTTP context of the WebSocket request: its cookies, its headers, its <see cref="HttpContext.User"/> and
    /// the services of its scope.
    /// <para>
    /// It is the request's own object, not a copy, and the web server uses it again for another request once this
    /// one has ended. So it can be read only while <see cref="IConnectionAuthenticator.AuthenticateAsync"/> runs,
    /// and only from that call, since an <see cref="Microsoft.AspNetCore.Http.HttpContext"/> is not safe to use from
    /// several threads: the gateway takes it away when the call returns. Take out what is needed later, such as a
    /// claim or the value of a header, and return it in <see cref="AuthenticationResult.Claims"/>.
    /// </para>
    /// <para>
    /// An authenticator that trusts a cookie must allow only the app's own origins; see docs/security.md.
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Read after the authenticator returned, or on a context that was created without one, as a test may do.
    /// </exception>
    /// <exception cref="ArgumentNullException">Set to <see langword="null"/>.</exception>
    public HttpContext HttpContext
    {
        get => _httpContext ?? throw new InvalidOperationException(
            "The HttpContext of the WebSocket request can be read only while IConnectionAuthenticator.AuthenticateAsync runs, "
            + "on a context that was created with one.");
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _httpContext = value;
        }
    }

    /// <summary>
    /// Takes the HTTP context away: from now on <see cref="HttpContext"/> throws. The gateway calls it when the
    /// authenticator has returned, however it ended. Calling it again changes nothing.
    /// </summary>
    internal void ReleaseHttpContext() => _httpContext = null;
}
