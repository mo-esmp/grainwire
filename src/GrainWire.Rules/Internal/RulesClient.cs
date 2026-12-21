using System.Buffers;
using System.Globalization;
using System.Text;

namespace GrainWire.Rules.Internal;

/// <summary>
/// Calls the rules service of one room type: at most <see cref="RulesOptions.MaxConcurrentCalls"/> calls at once,
/// each bounded in time and in the size of its answer. Not grain code: it touches no room state, runs its
/// continuations on the thread pool, and returns a decision that is read and checked whole.
/// </summary>
internal sealed class RulesClient : IDisposable
{
    // The part of an error answer that is shown in the exception: enough to see what the service said.
    private const int ErrorBodyBytes = 1024;

    private readonly string _roomType;
    private readonly RulesOptions _options;
    private readonly Uri _url;
    private readonly HttpMessageInvoker _invoker;
    private readonly ArrayPool<byte> _pool;
    private readonly TimeProvider _time;
    private readonly RulesSigner? _signer;
    private readonly SemaphoreSlim _slots;
    private int _waiting;

    /// <summary>Creates the client of one room type.</summary>
    /// <param name="roomType">The room type, for the messages.</param>
    /// <param name="options">Its options, already checked.</param>
    /// <param name="handler">The handler the calls go through; disposed with the client.</param>
    /// <param name="pool">The pool of the request and answer buffers.</param>
    /// <param name="time">The clock of the signature's timestamp.</param>
    public RulesClient(string roomType, RulesOptions options, HttpMessageHandler handler, ArrayPool<byte> pool, TimeProvider time)
    {
        _roomType = roomType;
        _options = options;

        // Not null: the options were checked when the silo started.
        _url = options.Url!;
        _invoker = new HttpMessageInvoker(handler, disposeHandler: true);
        _pool = pool;
        _time = time;
        _signer = options.SigningSecret is { } secret ? new RulesSigner(secret) : null;
        _slots = new SemaphoreSlim(options.MaxConcurrentCalls, options.MaxConcurrentCalls);
    }

    /// <summary>The options the client was made with.</summary>
    public RulesOptions Options => _options;

    /// <summary>How many calls wait for a slot now.</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// Makes the room type's own handler: a bounded pool of connections that are renewed every two minutes, so that a
    /// change of DNS is picked up, and that are dropped rather than drained when an answer is not read to its end.
    /// </summary>
    /// <param name="options">The room type's options.</param>
    /// <returns>The handler.</returns>
    public static SocketsHttpHandler CreateHandler(RulesOptions options) => new()
    {
        MaxConnectionsPerServer = options.MaxConcurrentCalls,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),

        // Shorter than the idle timeout of common servers (Python's http.server sample closes after 30 s), so that
        // the bridge closes an idle connection before the service does and never sends on one that is closing.
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15),

        // An answer over MaxDecisionBytes, or an error answer, is not read to its end: the connection is closed
        // instead of being drained of up to a megabyte for reuse.
        MaxResponseDrainSize = 0,
        AllowAutoRedirect = false,
        UseCookies = false,
    };

    /// <summary>
    /// Sends one request and reads the decision.
    /// </summary>
    /// <param name="request">What happened in the room, with its state.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The decision, checked whole. The caller disposes it once it has applied it.</returns>
    /// <exception cref="RulesServiceException">
    /// The service could not be reached, answered with an error status, did not answer in time, had too many calls
    /// waiting already, or sent an answer that is too large or not a valid decision.
    /// </exception>
    /// <exception cref="RulesPayloadException">The client's payload in <paramref name="request"/> is not valid JSON.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    public async Task<RulesDecision> DecideAsync(RulesRequest request, CancellationToken cancellationToken = default)
    {
        // One bound for the whole exchange: the wait for a slot, the send and the whole answer.
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        bool slot = false;
        try
        {
            await TakeSlotAsync(timeout.Token).ConfigureAwait(false);
            slot = true;

            // Built only once the call has its slot, so that calls waiting for one hold no buffer.
            using HttpRequestMessage message = Build(request, out PooledRequestContent content);
            try
            {
                using HttpResponseMessage response = await _invoker.SendAsync(message, timeout.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    throw await ErrorAsync(response, timeout.Token).ConfigureAwait(false);
                }

                (byte[] buffer, int length) = await ReadAsync(response, timeout.Token).ConfigureAwait(false);
                return RulesDecision.Read(_pool, buffer, length, request.Input.Kind, _options.MaxStateBytes);
            }
            finally
            {
                content.Release();
            }
        }
        catch (Exception ex) when (ex is not (RulesServiceException or RulesPayloadException))
        {
            if (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new RulesServiceException(
                    $"The rules service of room type '{_roomType}' did not answer within {Seconds(_options.Timeout)} (RulesOptions.Timeout).", ex);
            }

            if (ex is HttpRequestException or IOException)
            {
                throw new RulesServiceException($"The rules service of room type '{_roomType}' could not be reached at {_url}: {ex.Message}", ex);
            }

            throw;
        }
        finally
        {
            if (slot)
            {
                _slots.Release();
            }
        }
    }

    /// <summary>Disposes the handler.</summary>
    public void Dispose()
    {
        _invoker.Dispose();
        _slots.Dispose();
    }

    private async ValueTask TakeSlotAsync(CancellationToken cancellationToken)
    {
        if (_slots.Wait(0, CancellationToken.None))
        {
            return;
        }

        if (Interlocked.Increment(ref _waiting) > _options.MaxWaitingCalls)
        {
            Interlocked.Decrement(ref _waiting);
            throw new RulesServiceException(
                $"The rules service of room type '{_roomType}' has {_options.MaxWaitingCalls} calls waiting already (RulesOptions.MaxWaitingCalls).");
        }

        try
        {
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }
    }

    private HttpRequestMessage Build(RulesRequest request, out PooledRequestContent content)
    {
        PooledBufferWriter writer = new(_pool, request.EstimatedSize);
        try
        {
            long timestamp = _time.GetUtcNow().ToUnixTimeSeconds();
            int offset = _signer is null ? 0 : RulesSigner.WritePrefix(writer, timestamp);
            request.WriteTo(writer);
            string? signature = _signer?.Sign(writer.WrittenSpan);
            (byte[] buffer, int length) = writer.Detach();
            content = new PooledRequestContent(_pool, buffer, offset, length - offset);
            HttpRequestMessage message = new(HttpMethod.Post, _url) { Content = content };
            if (signature is not null)
            {
                message.Headers.TryAddWithoutValidation(RulesSigner.TimestampHeader, timestamp.ToString(CultureInfo.InvariantCulture));
                message.Headers.TryAddWithoutValidation(RulesSigner.SignatureHeader, signature);
            }

            return message;
        }
        finally
        {
            // Returns the array unless it was handed to the content.
            writer.Dispose();
        }
    }

    private async Task<(byte[] Buffer, int Length)> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        int max = _options.MaxDecisionBytes;
        long? declared = response.Content.Headers.ContentLength;
        if (declared > max)
        {
            throw TooLarge($"of {declared} bytes");
        }

        Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        // One byte over the bound is how an answer with no Content-Length is found to be too large.
        int limit = max == int.MaxValue ? max : max + 1;
        byte[] buffer = _pool.Rent(declared is { } size ? (int)Math.Max(size, 1) : Math.Min(limit, 16 * 1024));
        int length = 0;
        try
        {
            while (true)
            {
                if (length >= limit)
                {
                    break;
                }

                if (length == buffer.Length)
                {
                    byte[] larger = _pool.Rent((int)Math.Min(limit, (long)buffer.Length * 2));
                    buffer.AsSpan(0, length).CopyTo(larger);
                    _pool.Return(buffer);
                    buffer = larger;
                }

                // Awaited to its end before the buffer can go back to the pool, so no read is left writing into it.
                int read = await body.ReadAsync(buffer.AsMemory(length, Math.Min(buffer.Length, limit) - length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
            }

            if (length > max)
            {
                // Read no further: the caller disposes the answer, which drops the connection.
                throw TooLarge("over that size, with no Content-Length");
            }

            return (buffer, length);
        }
        catch
        {
            _pool.Return(buffer);
            throw;
        }
    }

    private async Task<RulesServiceException> ErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string body = "";
        byte[] buffer = _pool.Rent(ErrorBodyBytes);
        try
        {
            Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            int length = 0;
            while (length < ErrorBodyBytes)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(length, ErrorBodyBytes - length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                length += read;
            }

            body = Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // The status is what matters; a body that cannot be read adds nothing.
        }
        finally
        {
            _pool.Return(buffer);
        }

        return new RulesServiceException(
            $"The rules service of room type '{_roomType}' answered {(int)response.StatusCode} {response.ReasonPhrase}: {body}");
    }

    private RulesServiceException TooLarge(string size) =>
        new($"The rules service of room type '{_roomType}' sent an answer {size}, over MaxDecisionBytes ({_options.MaxDecisionBytes}).");

    private static string Seconds(TimeSpan timeout) => $"{timeout.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s";
}
