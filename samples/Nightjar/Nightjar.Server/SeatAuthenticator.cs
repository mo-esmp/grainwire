using System.Security.Cryptography;
using System.Text;
using GrainWire;
using GrainWire.Server;

namespace NightjarSample.Server;

/// <summary>
/// Knows a player by a secret their browser made up, sent as the access token. The game has no accounts, but a seat must
/// be nobody else's: the partner reads the player id of the other side in the list of members, and could otherwise sit
/// down in their place and see what they see. So the id is a hash of the secret, and only who has the secret has the id.
/// </summary>
public sealed class SeatAuthenticator : IConnectionAuthenticator
{
    private const int ShortestSecret = 32;
    private const int LongestSecret = 128;

    /// <summary>The player id that belongs to a secret.</summary>
    public static PlayerId PlayerOf(string secret) =>
        new("p-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)).AsSpan(0, 16)));

    /// <inheritdoc/>
    public ValueTask<AuthenticationResult> AuthenticateAsync(ConnectionAuthContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult(context.Token is { Length: >= ShortestSecret and <= LongestSecret } secret
            ? AuthenticationResult.Success(PlayerOf(secret))
            : AuthenticationResult.Fail($"The token is a secret of {ShortestSecret} to {LongestSecret} characters."));
}
