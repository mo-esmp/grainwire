using System.Collections.ObjectModel;

namespace GrainWire.Server;

/// <summary>
/// What an <see cref="IConnectionAuthenticator"/> decided about a connecting client: who the client is, with its
/// claims and how long it may stay connected, or why it is refused.
/// </summary>
public sealed class AuthenticationResult
{
    private AuthenticationResult(bool succeeded, PlayerId player, IReadOnlyDictionary<string, string>? claims, DateTimeOffset? expiresAt, string? failureReason)
    {
        Succeeded = succeeded;
        Player = player;
        Claims = claims ?? ReadOnlyDictionary<string, string>.Empty;
        ExpiresAt = expiresAt;
        FailureReason = failureReason;
    }

    /// <summary>True when the client is let in as <see cref="Player"/>; false when it is refused for <see cref="FailureReason"/>.</summary>
    public bool Succeeded { get; }

    /// <summary>Who the client is. The default value when <see cref="Succeeded"/> is false.</summary>
    public PlayerId Player { get; }

    /// <summary>What the authenticator knows about the player, handed to the room with every join. Empty when there are none.</summary>
    public IReadOnlyDictionary<string, string> Claims { get; }

    /// <summary>
    /// When the credentials the client connected with stop being valid, usually the token's <c>exp</c>; or
    /// <see langword="null"/>, when the connection may stay until it ends for another reason.
    /// <para>
    /// The gateway closes the connection with MQTT reason code 0xA0 (maximum connect time) at a moment it draws
    /// between this time and <see cref="GrainWireGatewayOptions.ExpirySpread"/> after it, never before. Both
    /// GrainWire clients then reconnect at once, with the token their token provider gives them, and join their
    /// rooms again; a client whose new token is refused stays out. An expiry at or before the gateway's clock at
    /// connect is a refusal: 0x86 (bad user name or password) with the reason "The token has expired.". An
    /// authenticator that allows for clock skew passes the expiry plus that allowance.
    /// </para>
    /// </summary>
    public DateTimeOffset? ExpiresAt { get; }

    /// <summary>Why the client is refused, sent to it as the reason string of the CONNACK; null when <see cref="Succeeded"/> is true.</summary>
    public string? FailureReason { get; }

    /// <summary>Lets the client in.</summary>
    /// <param name="player">Who the client is: 1 to 256 characters. Any other value refuses the client.</param>
    /// <param name="claims">What the authenticator knows about the player, for the rooms; null for none.</param>
    /// <param name="expiresAt">
    /// When the credentials stop being valid, or null for never: see <see cref="ExpiresAt"/>. One that has already
    /// passed refuses the client.
    /// </param>
    /// <returns>The result to return from <see cref="IConnectionAuthenticator.AuthenticateAsync"/>.</returns>
    public static AuthenticationResult Success(PlayerId player, IReadOnlyDictionary<string, string>? claims = null, DateTimeOffset? expiresAt = null) =>
        new(true, player, claims, expiresAt, null);

    /// <summary>Refuses the client with MQTT reason code 0x86 (bad user name or password).</summary>
    /// <param name="reason">Why, sent to the client as the CONNACK's reason string.</param>
    /// <returns>The result to return from <see cref="IConnectionAuthenticator.AuthenticateAsync"/>.</returns>
    public static AuthenticationResult Fail(string reason) => new(false, default, null, null, reason);
}
