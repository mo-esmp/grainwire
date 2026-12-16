using GrainWire.Storage;

namespace GrainWire.Internal;

/// <summary>
/// Looks up and records the commands a player's <see cref="DedupLog"/> remembers.
/// </summary>
internal static class CommandDedup
{
    /// <summary>
    /// Finds a remembered command.
    /// </summary>
    /// <returns>True when <paramref name="commandId"/> is remembered; <paramref name="result"/> is then the handler's result, or null when it returned none.</returns>
    public static bool TryFind(DedupLog log, string commandId, out byte[]? result)
    {
        // Newest first: a retry is most likely of a recent command.
        List<string> ids = log.CommandIds;
        for (int i = ids.Count - 1; i >= 0; i--)
        {
            if (ids[i] == commandId)
            {
                result = log.Results?.GetValueOrDefault(commandId);
                return true;
            }
        }

        result = null;
        return false;
    }

    /// <summary>
    /// Remembers a command that succeeded, then forgets the oldest ones the limits no longer cover: the newest
    /// <paramref name="capacity"/> stay, and so does any younger than <paramref name="window"/>, up to 16 times
    /// <paramref name="capacity"/>.
    /// </summary>
    /// <param name="log">The player's log.</param>
    /// <param name="commandId">The command id, which the log does not hold yet.</param>
    /// <param name="result">The handler's serialized result, or null when it returned none.</param>
    /// <param name="now">When the command was handled, in UTC ticks.</param>
    /// <param name="capacity">How many command ids are always remembered.</param>
    /// <param name="window">How long a command id is remembered beyond <paramref name="capacity"/>.</param>
    public static void Remember(DedupLog log, string commandId, byte[]? result, long now, int capacity, TimeSpan window)
    {
        List<string> ids = log.CommandIds;
        ids.Add(commandId);
        log.At.Add(now);
        if (result is not null)
        {
            (log.Results ??= new(StringComparer.Ordinal))[commandId] = result;
        }

        int excess = ids.Count - capacity;
        if (excess <= 0)
        {
            return;
        }

        // Entries are in time order, so trimming walks from the oldest. The hard cap is a safety limit: past it the
        // oldest go even if they are still inside the window.
        long cutoff = now - window.Ticks;
        int hardExcess = ids.Count - (capacity * 16);
        int remove = 0;
        while (remove < excess && (log.At[remove] < cutoff || remove < hardExcess))
        {
            remove++;
        }

        if (remove == 0)
        {
            return;
        }

        if (log.Results is { } results)
        {
            for (int i = 0; i < remove; i++)
            {
                results.Remove(ids[i]);
            }

            if (results.Count == 0)
            {
                log.Results = null;
            }
        }

        ids.RemoveRange(0, remove);
        log.At.RemoveRange(0, remove);
    }
}
