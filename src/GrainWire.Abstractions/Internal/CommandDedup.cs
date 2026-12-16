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
                result = log.Results?.GetValueOrDefault(log.First + i) is { } stored ? Convert.FromBase64String(stored) : null;
                return true;
            }
        }

        result = null;
        return false;
    }

    /// <summary>
    /// Remembers a command that succeeded, and forgets the oldest ones the limits no longer cover: the newest
    /// <paramref name="capacity"/> stay, this one included, and so does any younger than <paramref name="window"/>, up
    /// to 16 times <paramref name="capacity"/>.
    /// </summary>
    /// <param name="log">The player's log.</param>
    /// <param name="commandId">The command id, which the log does not hold yet.</param>
    /// <param name="result">The handler's serialized result, or null when it returned none.</param>
    /// <param name="now">When the command was handled, in UTC ticks.</param>
    /// <param name="capacity">How many command ids are always remembered.</param>
    /// <param name="window">How long a command id is remembered beyond <paramref name="capacity"/>.</param>
    public static void Remember(DedupLog log, string commandId, byte[]? result, long now, int capacity, TimeSpan window)
    {
        // Forget first, counting the command about to join, so that the lists never grow past their bound: appending
        // first would double their arrays at the cap only to trim them back.
        Forget(log, log.CommandIds.Count + 1, now, capacity, window);

        log.CommandIds.Add(commandId);
        log.At.Add(now);
        if (result is not null)
        {
            (log.Results ??= [])[log.First + log.CommandIds.Count - 1] = Convert.ToBase64String(result);
        }
    }

    // Removes the oldest entries the limits no longer cover once the log holds count entries. Entries are in time
    // order, so this walks from the oldest; the command about to join is the newest and never one of them. The hard
    // cap is a safety limit: past it the oldest go even if they are still inside the window.
    private static void Forget(DedupLog log, int count, long now, int capacity, TimeSpan window)
    {
        int excess = count - capacity;
        if (excess <= 0)
        {
            return;
        }

        long cutoff = now - window.Ticks;
        int hardExcess = count - (capacity * 16);
        int remove = 0;
        while (remove < excess && remove < log.At.Count && (log.At[remove] < cutoff || remove < hardExcess))
        {
            remove++;
        }

        if (remove == 0)
        {
            return;
        }

        if (log.Results is { } results)
        {
            for (long ordinal = log.First; ordinal < log.First + remove; ordinal++)
            {
                results.Remove(ordinal);
            }

            if (results.Count == 0)
            {
                log.Results = null;
            }
        }

        log.CommandIds.RemoveRange(0, remove);
        log.At.RemoveRange(0, remove);
        log.First += remove;
    }
}
