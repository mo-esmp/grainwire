using System.Collections.Concurrent;

namespace GrainWire.Bench;

/// <summary>The requests of one client that wait for their reply, by command id. Thread-safe.</summary>
public sealed class PendingReplies
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _waiting = new();

    /// <summary>The requests waiting for their reply now.</summary>
    public int Count => _waiting.Count;

    /// <summary>Starts waiting for the reply to <paramref name="command"/>: true when it is <c>ok</c>, false otherwise.</summary>
    public Task<bool> Add(string command)
    {
        TaskCompletionSource<bool> waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[command] = waiting;
        return waiting.Task;
    }

    /// <summary>Answers the request <paramref name="command"/>. False when nothing waits for it, or not any more.</summary>
    public bool Complete(string command, bool ok) =>
        _waiting.TryRemove(command, out TaskCompletionSource<bool>? waiting) && waiting.TrySetResult(ok);

    /// <summary>Stops waiting for <paramref name="command"/>, as when its wait timed out.</summary>
    public void Forget(string command) => _waiting.TryRemove(command, out _);

    /// <summary>
    /// Answers every waiting request false. For a link the benchmark aborted: the gateway sends a reply on the
    /// connection that carried the request, so none of these can come any more.
    /// </summary>
    public void FailAll()
    {
        foreach (string command in _waiting.Keys)
        {
            Complete(command, ok: false);
        }
    }
}
