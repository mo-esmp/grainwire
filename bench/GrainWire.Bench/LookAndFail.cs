using System.Diagnostics;

namespace GrainWire.Bench;

/// <summary>
/// For <c>run --look</c>: someone looking at the rooms on the dashboard, as its page does. It asks for the list of rooms
/// and for one room, one question of each kind at a time, the next a period after the last was answered.
/// </summary>
/// <param name="dashboard">The dashboard's address, ending in a slash, such as <c>http://127.0.0.1:5000/grainwire/</c>.</param>
/// <param name="roomType">The type of the room looked at.</param>
/// <param name="roomId">The id of the room looked at.</param>
public sealed class DashboardLook(string dashboard, string roomType, string roomId)
{
    private int _failed;
    private string? _firstFailure;

    /// <summary>How long each answered question for the list took, from asking to the last byte of the answer.</summary>
    public Stats Lists { get; } = new();

    /// <summary>How long each answered question for the room took, from asking to the last byte of the answer.</summary>
    public Stats Rooms { get; } = new();

    /// <summary>Questions that were not answered with a success: another status, an error or no answer within 10 s.</summary>
    public int Failed => Volatile.Read(ref _failed);

    /// <summary>What the first failed question got; null when none failed.</summary>
    public string? FirstFailure => Volatile.Read(ref _firstFailure);

    /// <summary>The room looked at, as a topic names it.</summary>
    public string Room => $"{roomType}/{roomId}";

    /// <summary>
    /// Asks until <paramref name="stop"/> is cancelled. A question being asked then is dropped, as the page drops it when
    /// its viewer leaves; it is neither an answer nor a failure.
    /// </summary>
    /// <param name="period">The time from an answer to the next question of the same kind.</param>
    /// <param name="stop">Ends the looking.</param>
    public async Task RunAsync(TimeSpan period, CancellationToken stop)
    {
        using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
        await Task.WhenAll(
            AskAsync("api/v1/rooms", Lists),
            AskAsync($"api/v1/rooms/{Uri.EscapeDataString(roomType)}/{Uri.EscapeDataString(roomId)}", Rooms));

        async Task AskAsync(string question, Stats answers)
        {
            while (!stop.IsCancellationRequested)
            {
                long started = Stopwatch.GetTimestamp();
                try
                {
                    using HttpResponseMessage response = await http.GetAsync(dashboard + question, stop);
                    await response.Content.ReadAsByteArrayAsync(stop);
                    if (response.IsSuccessStatusCode)
                    {
                        answers.Record(Stopwatch.GetElapsedTime(started));
                    }
                    else
                    {
                        Fail($"{question}: {(int)response.StatusCode}");
                    }

                    await Task.Delay(period, stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
                {
                    // The client's own timeout ends in a TaskCanceledException that stop did not ask for.
                    Fail($"{question}: {e.Message}");
                }
            }
        }
    }

    private void Fail(string what)
    {
        Interlocked.Increment(ref _failed);
        Interlocked.CompareExchange(ref _firstFailure, what, null);
    }
}

/// <summary>
/// For <c>run --failing</c>: players that send the command <c>fail</c>, which the room's handler throws for, each once
/// every period. They are counted here and in no latency.
/// </summary>
public sealed class FailingCommands
{
    private int _sent;
    private int _accepted;

    /// <summary>Failing commands sent.</summary>
    public int Sent => Volatile.Read(ref _sent);

    /// <summary>Failing commands a room accepted, where none should be: every one should fail.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>
    /// Sends from every sender until <paramref name="stop"/> is cancelled, each starting at a random time in the first
    /// period so that the rooms are spread over it. A command being sent then is still waited for, within its 60 s.
    /// </summary>
    /// <param name="senders">The players that send, each with its room.</param>
    /// <param name="period">The time between two commands of one sender.</param>
    /// <param name="stop">Ends the sending.</param>
    public Task RunAsync(IReadOnlyList<(BenchClient Client, string Room)> senders, TimeSpan period, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(senders);
        return Task.WhenAll(senders.Select(sender => Task.Run(() => SendAsync(sender.Client, sender.Room))));

        async Task SendAsync(BenchClient client, string room)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * period.TotalMilliseconds), stop);
                while (!stop.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _sent);
                    if (await client.FailAsync(room))
                    {
                        Interlocked.Increment(ref _accepted);
                    }

                    await Task.Delay(period, stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The time is over.
            }
        }
    }
}
