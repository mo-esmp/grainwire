using System.Globalization;
using GrainWire.Server;

namespace GrainWire.Tests.Support;

/// <summary>
/// The development authenticator's rule, the user name is the player, with tokens that can expire, for the tests
/// of connection expiry. A token made by <see cref="Token"/> expires that many milliseconds after the client
/// connects, or before it for a negative number; one made by <see cref="TokenUntil"/> expires at that moment, so
/// that several connections can share it; any other token never expires. The test host uses it too, for the
/// TypeScript client's tests.
/// </summary>
public sealed class ExpiringAuthenticator : IConnectionAuthenticator
{
    private const string Prefix = "expires-in-ms:";
    private const string AtPrefix = "expires-at-ms:";

    /// <summary>A token that expires <paramref name="milliseconds"/> after the client connects with it.</summary>
    public static string Token(int milliseconds) => Prefix + milliseconds.ToString(CultureInfo.InvariantCulture);

    /// <summary>A token that expires at <paramref name="expiresAt"/>, to the millisecond, whenever the client connects with it.</summary>
    public static string TokenUntil(DateTimeOffset expiresAt) => AtPrefix + expiresAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);

    public ValueTask<AuthenticationResult> AuthenticateAsync(ConnectionAuthContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(context.UserName))
        {
            return ValueTask.FromResult(AuthenticationResult.Fail("A user name is required."));
        }

        DateTimeOffset? expiresAt = null;
        if (context.Token is { } token
            && token.StartsWith(Prefix, StringComparison.Ordinal)
            && int.TryParse(token.AsSpan(Prefix.Length), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int milliseconds))
        {
            expiresAt = DateTimeOffset.UtcNow.AddMilliseconds(milliseconds);
        }
        else if (context.Token is { } at
            && at.StartsWith(AtPrefix, StringComparison.Ordinal)
            && long.TryParse(at.AsSpan(AtPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out long unixMilliseconds))
        {
            expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds);
        }

        return ValueTask.FromResult(AuthenticationResult.Success(new PlayerId(context.UserName), expiresAt: expiresAt));
    }
}
