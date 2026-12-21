using System.Net;

namespace GrainWire.Rules;

/// <summary>
/// The rules service of one room type, set with <see cref="RulesSiloExtensions.AddRules"/>. Every option is checked
/// when the silo starts: an invalid one stops it.
/// </summary>
public sealed class RulesOptions
{
    /// <summary>The default of <see cref="Timeout"/>: 3 seconds.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    /// <summary>The default of <see cref="MaxConcurrentCalls"/>.</summary>
    public const int DefaultMaxConcurrentCalls = 16;

    /// <summary>The default of <see cref="MaxWaitingCalls"/>.</summary>
    public const int DefaultMaxWaitingCalls = 1_000;

    /// <summary>The default of <see cref="MaxStateBytes"/>: 256 KiB.</summary>
    public const int DefaultMaxStateBytes = 256 * 1024;

    /// <summary>The default of <see cref="MaxDecisionBytes"/>: 1 MiB.</summary>
    public const int DefaultMaxDecisionBytes = 1024 * 1024;

    /// <summary>The shortest <see cref="SigningSecret"/> accepted.</summary>
    public const int MinSigningSecretLength = 32;

    /// <summary>
    /// The full address the room posts every request to, for example <c>https://rules.internal/chess/decide</c>.
    /// Required; absolute, <c>http</c> or <c>https</c>.
    /// </summary>
    public Uri? Url { get; set; }

    /// <summary>
    /// The secret every request is signed with (the <c>GrainWire-Signature</c> header, HMAC-SHA256 over the timestamp
    /// and the body), so that the service can tell the room's requests from anyone else's. At least
    /// <see cref="MinSigningSecretLength"/> characters when set. None: requests are not signed, and a
    /// <see cref="Url"/> that is not loopback is warned about when the silo starts.
    /// </summary>
    public string? SigningSecret { get; set; }

    /// <summary>
    /// How long one call may take, all of it: the wait for a free slot, connecting, sending, and reading the whole
    /// answer. Past it the call fails with <see cref="RulesServiceException"/> and the room operation is undone.
    /// Default 3 seconds. Keep it well below the clients' request timeout.
    /// </summary>
    public TimeSpan Timeout { get; set; } = DefaultTimeout;

    /// <summary>
    /// How many calls of this room type are on the wire at once, and so how many connections the room type opens to the
    /// service. Further calls wait, holding no buffer. Default 16.
    /// </summary>
    public int MaxConcurrentCalls { get; set; } = DefaultMaxConcurrentCalls;

    /// <summary>
    /// How many calls may wait for a slot. A call that would be one more fails at once with
    /// <see cref="RulesServiceException"/>, and its operation is undone. Default 1,000.
    /// </summary>
    public int MaxWaitingCalls { get; set; } = DefaultMaxWaitingCalls;

    /// <summary>
    /// The largest <c>state</c> a decision may carry, in bytes of UTF-8 JSON. A decision with a larger one is refused
    /// and its operation undone, so the stored state never exceeds it. A state stored before the limit was lowered is
    /// still sent, with a warning once per activation, so that the service can shrink it. Default 256 KiB.
    /// </summary>
    public int MaxStateBytes { get; set; } = DefaultMaxStateBytes;

    /// <summary>
    /// The largest answer read from the service, in bytes. Past it (or with a larger <c>Content-Length</c>) reading
    /// stops, the connection is dropped and the operation is undone. It bounds everything a decision can store: state,
    /// views and effects. Default 1 MiB.
    /// </summary>
    public int MaxDecisionBytes { get; set; } = DefaultMaxDecisionBytes;

    /// <summary>
    /// True to send the whole roster (<c>members</c>) with every request. Off by default: it grows with every
    /// spectator, and the sender's role, which is what rules usually need, comes with each input anyway.
    /// </summary>
    public bool SendMembers { get; set; }

    /// <summary>
    /// Makes the handler the room type's calls go through, in place of the room type's own (a
    /// <see cref="SocketsHttpHandler"/> with at most <see cref="MaxConcurrentCalls"/> connections, renewed every two
    /// minutes so that a change of DNS is picked up). Use it for client certificates, a proxy, or a handler from
    /// <c>IHttpClientFactory</c>. Called once per room type; the handler is disposed with the silo.
    /// <see cref="MaxConcurrentCalls"/> still bounds the calls.
    /// </summary>
    public Func<IServiceProvider, HttpMessageHandler>? HandlerFactory { get; set; }

    /// <summary>
    /// Checks the options of <paramref name="roomType"/>.
    /// </summary>
    /// <param name="roomType">The room type, for the messages.</param>
    /// <returns>What is wrong, one message per problem; empty when nothing is.</returns>
    internal List<string> Validate(string roomType)
    {
        List<string> problems = [];
        string where = $"The rules service of room type '{roomType}'";
        if (Url is null)
        {
            problems.Add($"{where} has no Url: set RulesOptions.Url in AddRules.");
        }
        else if (!Url.IsAbsoluteUri || (Url.Scheme != Uri.UriSchemeHttp && Url.Scheme != Uri.UriSchemeHttps))
        {
            problems.Add($"{where} has the Url '{Url}', which is not an absolute http or https address.");
        }

        if (SigningSecret is { Length: < MinSigningSecretLength })
        {
            problems.Add($"{where} has a SigningSecret of {SigningSecret.Length} characters; it needs at least {MinSigningSecretLength}.");
        }

        if (Timeout <= TimeSpan.Zero || Timeout.TotalMilliseconds > int.MaxValue)
        {
            problems.Add($"{where} has a Timeout of {Timeout}; it must be positive and finite.");
        }

        AtLeastOne(problems, where, nameof(MaxConcurrentCalls), MaxConcurrentCalls);
        AtLeastOne(problems, where, nameof(MaxWaitingCalls), MaxWaitingCalls);
        AtLeastOne(problems, where, nameof(MaxStateBytes), MaxStateBytes);
        AtLeastOne(problems, where, nameof(MaxDecisionBytes), MaxDecisionBytes);
        return problems;
    }

    /// <summary>
    /// True when <see cref="Url"/> names this machine, where an unsigned request cannot be sent by anyone else on
    /// the network.
    /// </summary>
    internal bool IsLoopback => Url is { IsAbsoluteUri: true } url
        && (url.IsLoopback || (IPAddress.TryParse(url.Host.Trim('[', ']'), out IPAddress? address) && IPAddress.IsLoopback(address)));

    private static void AtLeastOne(List<string> problems, string where, string name, int value)
    {
        if (value < 1)
        {
            problems.Add($"{where} has {name} = {value}; it must be at least 1.");
        }
    }

    /// <summary>A copy, so that a room type's client keeps the options it was made with.</summary>
    internal RulesOptions Clone() => (RulesOptions)MemberwiseClone();
}
