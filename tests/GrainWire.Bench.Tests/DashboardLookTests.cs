using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GrainWire.Bench.Tests;

public class DashboardLookTests
{
    private static readonly TimeSpan s_period = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Questions_that_fail_are_spaced_by_the_period_as_answered_ones_are()
    {
        // The server answers each question with bytes that are not HTTP: every question fails at once. (A connection closed
        // before any answer would be asked again by HttpClient itself, which is not the looker asking.)
        await using QuestionServer server = new(answer: false);
        DashboardLook look = new(server.Dashboard, "bench", "room-0");
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(1.5));
        await look.RunAsync(s_period, stop.Token).WaitAsync(s_limit);

        Assert.True(look.Failed >= 2, $"{look.Failed} questions failed");
        AssertSpaced(server.Questions, s_period);
    }

    [Fact]
    public async Task Questions_that_get_no_answer_are_spaced_by_the_period_after_their_timeout()
    {
        // The server reads each question and never answers: every question times out.
        await using QuestionServer server = new(answer: null);
        DashboardLook look = new(server.Dashboard, "bench", "room-0", answerTimeout: TimeSpan.FromMilliseconds(50));
        using CancellationTokenSource stop = new(TimeSpan.FromSeconds(1.5));
        await look.RunAsync(s_period, stop.Token).WaitAsync(s_limit);

        Assert.True(look.Failed >= 2, $"{look.Failed} questions failed");
        AssertSpaced(server.Questions, s_period);
    }

    /// <summary>Every two questions of the same kind are at least the period apart (less a little for the clocks).</summary>
    private static void AssertSpaced(IEnumerable<(long Timestamp, string Path)> questions, TimeSpan period)
    {
        foreach (IGrouping<string, (long Timestamp, string Path)> kind in questions.GroupBy(question => question.Path))
        {
            long[] times = [.. kind.Select(question => question.Timestamp).Order()];
            Assert.True(times.Length >= 2, $"{kind.Key} was asked {times.Length} time(s)");
            for (int i = 1; i < times.Length; i++)
            {
                TimeSpan gap = Stopwatch.GetElapsedTime(times[i - 1], times[i]);
                Assert.True(gap >= period - TimeSpan.FromMilliseconds(30), $"{kind.Key} was asked again after {gap.TotalMilliseconds:F0} ms");
            }
        }
    }

    /// <summary>
    /// A server on a free local port that notes the path of every question it reads, then answers with bytes that are not
    /// HTTP and closes the connection (<c>answer: false</c>), or holds it open without answering (<c>answer: null</c>).
    /// </summary>
    private sealed class QuestionServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentQueue<(long Timestamp, string Path)> _questions = new();
        private readonly ConcurrentBag<TcpClient> _held = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;
        private readonly bool? _answer;

        public QuestionServer(bool? answer)
        {
            _answer = answer;
            _listener.Start();
            Dashboard = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/grainwire/";
            _accepting = AcceptAsync();
        }

        public string Dashboard { get; }

        public IReadOnlyCollection<(long Timestamp, string Path)> Questions => _questions;

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    _ = ReadAsync(client);
                }
            }
            catch (OperationCanceledException)
            {
                // Disposed.
            }
        }

        private async Task ReadAsync(TcpClient client)
        {
            try
            {
                byte[] buffer = new byte[4096];
                int read = await client.GetStream().ReadAsync(buffer, _stop.Token);
                string request = Encoding.ASCII.GetString(buffer, 0, read);
                string[] line = request.Split(' ', 3);
                if (line.Length >= 2)
                {
                    _questions.Enqueue((Stopwatch.GetTimestamp(), line[1]));
                }

                if (_answer is null)
                {
                    _held.Add(client);
                    return;
                }

                await client.GetStream().WriteAsync("not HTTP\r\n\r\n"u8.ToArray(), _stop.Token);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException)
            {
                // Disposed, or the client went.
            }

            client.Dispose();
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting.WaitAsync(s_limit);
            foreach (TcpClient client in _held)
            {
                client.Dispose();
            }

            _stop.Dispose();
        }
    }
}
