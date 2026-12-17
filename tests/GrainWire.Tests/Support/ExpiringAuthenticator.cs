using System.Globalization;
using GrainWire.Server;

namespace GrainWire.Tests.Support;

/// <summary>
/// The development authenticator's rule, the user name is the player, with tokens that can expire, for the tests
/// of connection expiry. A token made by <see cref="Token"/> expires that many milliseconds after the client
/// connects, or before it for a negative number; any other token never expires. The test host uses it too, for the
/// TypeScript client's tests.
/// </summary>
public sealed class ExpiringAuthenticator : IConnectionAuthenticator
{
    private const string Prefix = "expires-in-ms:";

    /// <summary>A token that expires <paramref name="milliseconds"/> after the client connects with it.</summary>
    public static string Token(int milliseconds) => Prefix + milliseconds.ToString(CultureInfo.InvariantCulture);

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

        return ValueTask.FromResult(AuthenticationResult.Success(new PlayerId(context.UserName), expiresAt: expiresAt));
    }
}
