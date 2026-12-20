using System.Diagnostics;

namespace GrainWire.Bench;

/// <summary>
/// For <c>run --look</c>: someone looking at the rooms on the dashboard. It asks for the list of rooms and for one room
/// (not the overview or the problems), one question of each kind at a time, the next a period after the last was
/// answered or failed.
/// </summary>
/// <param name="dashboard">The dashboard's address, ending in a slash, such as <c>http://127.0.0.1:5000/grainwire/</c>.</param>
/// <param name="roomType">The type of the room looked at.</param>
/// <param name="roomId">The id of the room looked at.</param>
/// <param name="answerTimeout">How long a question waits for its answer before it has failed; 10 s when null.</param>
public sealed class DashboardLook(string dashboard, string roomType, string roomId, TimeSpan? answerTimeout = null)
{
    private int _failed;
    private string? _firstFailure;

    /// <summary>How long each answered question for the list took, from asking to the last byte of the answer.</summary>
    public Stats Lists { get; } = new();

    /// <summary>How long each answered question for the room took, from asking to the last byte of the answer.</summary>
    public Stats Rooms { get; } = new();

    /// <summary>Questions that were not answered with a success: another status, an error or no answer in time.</summary>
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
        using HttpClient http = new() { Timeout = answerTimeout ?? TimeSpan.FromSeconds(10) };
        await Task.WhenAll(
            AskAsync("api/v1/rooms", Lists),
            AskAsync($"api/v1/room?type={Uri.EscapeDataString(roomType)}&id={Uri.EscapeDataString(roomId)}", Rooms));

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

                // After every question, answered or failed, as the page's poller waits: a gateway that refuses is not
                // asked again at once.
                try
                {
                    await Task.Delay(period, stop);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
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
    private int _refused;
    private int _unanswered;
    private int _accepted;

    /// <summary>Failing commands sent, or tried: <see cref="Refused"/>, <see cref="Unanswered"/> and <see cref="Accepted"/> together.</summary>
    public int Sent => Volatile.Read(ref _sent);

    /// <summary>Failing commands the room refused, as it should: the handler threw.</summary>
    public int Refused => Volatile.Read(ref _refused);

    /// <summary>Failing commands that got no reply in time, or could not be sent.</summary>
    public int Unanswered => Volatile.Read(ref _unanswered);

    /// <summary>Failing commands a room accepted, where none should be: every one should fail.</summary>
    public int Accepted => Volatile.Read(ref _accepted);

    /// <summary>
    /// Sends from every sender until <paramref name="stop"/> is cancelled, each starting at a random time in the first
    /// period so that the rooms are spread over it. A command being sent then is still waited for, within its own limit.
    /// </summary>
    /// <param name="senders">
    /// Each sends one failing command and returns its reply: false when it was refused, true when it was accepted, and
    /// null when there was none. One that throws could not send, and counts as without a reply.
    /// </param>
    /// <param name="period">The time between two commands of one sender.</param>
    /// <param name="stop">Ends the sending.</param>
    public Task RunAsync(IReadOnlyList<Func<Task<bool?>>> senders, TimeSpan period, CancellationToken stop)
    {
        ArgumentNullException.ThrowIfNull(senders);
        return Task.WhenAll(senders.Select(sender => Task.Run(() => SendAsync(sender))));

        async Task SendAsync(Func<Task<bool?>> send)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.NextDouble() * period.TotalMilliseconds), stop);
                while (!stop.IsCancellationRequested)
                {
                    Interlocked.Increment(ref _sent);
                    bool? reply;
                    try
                    {
                        reply = await send();
                    }
                    catch (Exception)
                    {
                        // A sender is not given stop, so any exception it throws, a cancellation of its own time limit
                        // included, is a command without a reply: it was counted as sent, so it must be counted here.
                        reply = null;
                    }

                    if (reply is null)
                    {
                        Interlocked.Increment(ref _unanswered);
                    }
                    else if (reply.Value)
                    {
                        Interlocked.Increment(ref _accepted);
                    }
                    else
                    {
                        Interlocked.Increment(ref _refused);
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
