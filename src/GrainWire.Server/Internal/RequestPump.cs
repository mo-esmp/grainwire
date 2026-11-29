using Microsoft.Extensions.Logging;

namespace GrainWire.Server.Internal;

/// <summary>
/// Handles the requests of every connection, with no worker while a connection is idle. The rule it keeps: a
/// connection's requests are handled one at a time, in the order they arrived, and at most
/// <paramref name="maxWaiting"/> wait behind the one being handled.
/// <para>
/// A request that arrives when nothing runs for its connection starts a drain on the thread pool; requests that
/// arrive meanwhile are linked behind it; the drain takes them in order and ends when none is left.
/// </para>
/// <para>
/// When a connection ends, no new request is accepted, every request accepted before is still handled, and
/// <paramref name="cleanUp"/> runs once, after the last of them.
/// </para>
/// </summary>
/// <param name="handle">Handles one request. An exception it throws is logged, and the next request is handled.</param>
/// <param name="cleanUp">Runs once for a connection that ended, after its last accepted request.</param>
/// <param name="maxWaiting">How many requests of one connection may wait behind the one being handled.</param>
/// <param name="log">Where a failed request or clean-up is logged.</param>
internal sealed class RequestPump(
    Func<GatewayConnection, InboundRequest, Task> handle,
    Func<GatewayConnection, Task> cleanUp,
    int maxWaiting,
    ILogger log)
{
    private int _inFlight;
    private volatile TaskCompletionSource? _idle;

    /// <summary>Drains and clean-ups that are running now.</summary>
    public int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>
    /// True when <see cref="Accept"/> would refuse a request of this connection as one too many. Asked from the
    /// connection's read path before the request is made, so that a request that is refused costs no copy of its payload.
    /// </summary>
    public bool IsFull(GatewayConnection connection) => connection.IsFull(maxWaiting);

    /// <summary>Takes a request from a connection's read path and returns at once.</summary>
    /// <returns>
    /// <see cref="RequestAdmission.Started"/> or <see cref="RequestAdmission.Queued"/> when the request will be
    /// handled; <see cref="RequestAdmission.Full"/> or <see cref="RequestAdmission.Closed"/> when it was not taken.
    /// </returns>
    public RequestAdmission Accept(GatewayConnection connection, InboundRequest request)
    {
        RequestAdmission admission = connection.TryAccept(request, maxWaiting);
        if (admission == RequestAdmission.Started)
        {
            // The connection is its own work item: starting a drain allocates nothing, and the request's
            // ExecutionContext (the HTTP request of the WebSocket) is not carried into the work.
            Interlocked.Increment(ref _inFlight);
            ThreadPool.UnsafeQueueUserWorkItem(connection, preferLocal: false);
        }

        return admission;
    }

    /// <summary>
    /// Tells the pump that a connection ended. The clean-up starts now if nothing runs for the connection, and
    /// otherwise after the last request that was accepted.
    /// </summary>
    public void Close(GatewayConnection connection)
    {
        if (connection.Close())
        {
            Interlocked.Increment(ref _inFlight);
            _ = CleanUpAsync(connection);
        }
    }

    /// <summary>
    /// Completes when no drain and no clean-up is running. Meant for the gateway's stop, after every connection has
    /// ended, and for tests. One waiter at a time: a later call replaces the earlier one's signal.
    /// </summary>
    public Task WhenIdleAsync()
    {
        TaskCompletionSource idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _idle = idle;

        // Written, then read; Finish decrements, then reads. Whichever comes second sees the other.
        if (Volatile.Read(ref _inFlight) == 0)
        {
            idle.TrySetResult();
        }

        return idle.Task;
    }

    /// <summary>Starts the drain of a connection whose <see cref="Accept"/> answered <see cref="RequestAdmission.Started"/>.</summary>
    internal void Drain(GatewayConnection connection) => _ = DrainAsync(connection);

    private async Task DrainAsync(GatewayConnection connection)
    {
        while (true)
        {
            InboundRequest? request = connection.TakeNext(out bool closed);
            if (request is null)
            {
                if (closed)
                {
                    await CleanUpAsync(connection);
                }
                else
                {
                    Finish();
                }

                return;
            }

            try
            {
                await handle(connection, request);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Unhandled error while processing a message from {ClientId}.", connection.ClientId);
            }
        }
    }

    private async Task CleanUpAsync(GatewayConnection connection)
    {
        try
        {
            await cleanUp(connection);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not clean up after {ClientId}.", connection.ClientId);
        }
        finally
        {
            Finish();
        }
    }

    private void Finish()
    {
        if (Interlocked.Decrement(ref _inFlight) == 0)
        {
            _idle?.TrySetResult();
        }
    }
}
