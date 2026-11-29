using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using GrainWire.Server.Internal;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// The rule a connection's requests keep with no worker while it is idle: one at a time, in the order they arrived,
/// at most a fixed number waiting; and after the connection ends, every accepted request still runs and the
/// clean-up comes last, once.
/// </summary>
public class RequestPumpTests
{
    private static readonly TimeSpan s_bound = TimeSpan.FromSeconds(20);

    private static InboundRequest Request(int number) => new(default, BitConverter.GetBytes(number));

    private static int NumberOf(InboundRequest request) => BitConverter.ToInt32(request.Payload);

    private static GatewayConnection Connection(RequestPump pump, int number = 0) =>
        new($"client-{number:D16}", new PlayerId("player"), ReadOnlyDictionary<string, string>.Empty, pump, commandBurst: 40);

    /// <summary>A pump whose handler does nothing, for the tests that drive a connection's queue by hand.</summary>
    private static RequestPump IdlePump(int maxWaiting = 32) =>
        new((_, _) => Task.CompletedTask, _ => Task.CompletedTask, maxWaiting, NullLogger.Instance);

    // The drain finding nothing and a request arriving take the same lock, so they happen in one of two orders.
    // These two tests force each order on the connection's queue itself, with no thread in between.

    [Fact]
    public void A_request_that_arrives_before_the_drain_finds_nothing_is_taken_by_that_drain()
    {
        GatewayConnection connection = Connection(IdlePump());
        Assert.Equal(RequestAdmission.Started, connection.TryAccept(Request(1), maxWaiting: 32));
        Assert.Equal(1, NumberOf(connection.TakeNext(out _)!));

        // The drain is handling request 1 when request 2 arrives: no second drain starts.
        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(2), maxWaiting: 32));

        Assert.Equal(2, NumberOf(connection.TakeNext(out _)!));
        Assert.Null(connection.TakeNext(out bool cleanUp));
        Assert.False(cleanUp);
    }

    [Fact]
    public void A_request_that_arrives_after_the_drain_found_nothing_starts_the_next_drain()
    {
        GatewayConnection connection = Connection(IdlePump());
        Assert.Equal(RequestAdmission.Started, connection.TryAccept(Request(1), maxWaiting: 32));
        Assert.Equal(1, NumberOf(connection.TakeNext(out _)!));

        // The drain finds nothing and stops being the drain, in one step.
        Assert.Null(connection.TakeNext(out _));

        // The request that arrives now is not left behind: it starts a drain of its own.
        Assert.Equal(RequestAdmission.Started, connection.TryAccept(Request(2), maxWaiting: 32));
        Assert.Equal(2, NumberOf(connection.TakeNext(out _)!));
        Assert.Null(connection.TakeNext(out _));
    }

    [Fact]
    public void At_most_the_limit_wait_behind_the_request_being_handled()
    {
        GatewayConnection connection = Connection(IdlePump());
        Assert.Equal(RequestAdmission.Started, connection.TryAccept(Request(1), maxWaiting: 2));
        Assert.Equal(1, NumberOf(connection.TakeNext(out _)!));   // being handled: it no longer waits

        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(2), maxWaiting: 2));
        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(3), maxWaiting: 2));
        Assert.Equal(RequestAdmission.Full, connection.TryAccept(Request(4), maxWaiting: 2));

        // One was taken, so one more fits; the refused one was not kept.
        Assert.Equal(2, NumberOf(connection.TakeNext(out _)!));
        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(5), maxWaiting: 2));
        Assert.Equal(3, NumberOf(connection.TakeNext(out _)!));
        Assert.Equal(5, NumberOf(connection.TakeNext(out _)!));
        Assert.Null(connection.TakeNext(out _));
    }

    /// <summary>
    /// The gateway asks before it copies a request's payload, so that a request that would be refused costs no copy.
    /// The answer is the one <see cref="GatewayConnection.TryAccept"/> would give at that moment.
    /// </summary>
    [Fact]
    public void A_connection_says_that_it_is_full_before_a_request_is_made_for_it()
    {
        RequestPump pump = IdlePump(maxWaiting: 2);
        GatewayConnection connection = Connection(pump);
        Assert.False(pump.IsFull(connection));
        Assert.Equal(RequestAdmission.Started, connection.TryAccept(Request(1), maxWaiting: 2));
        Assert.Equal(1, NumberOf(connection.TakeNext(out _)!));   // being handled: it no longer waits

        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(2), maxWaiting: 2));
        Assert.False(pump.IsFull(connection));
        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(3), maxWaiting: 2));
        Assert.True(pump.IsFull(connection));
        Assert.Equal(RequestAdmission.Full, connection.TryAccept(Request(4), maxWaiting: 2));

        // One was taken, so one more fits.
        Assert.Equal(2, NumberOf(connection.TakeNext(out _)!));
        Assert.False(pump.IsFull(connection));

        // A connection that has ended is not "full": what it is told is that it is closed, as before.
        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(5), maxWaiting: 2));
        Assert.True(pump.IsFull(connection));
        Assert.False(connection.Close());
        Assert.False(pump.IsFull(connection));
        Assert.Equal(RequestAdmission.Closed, connection.TryAccept(Request(6), maxWaiting: 2));
    }

    [Fact]
    public void After_the_close_nothing_is_accepted_and_the_drain_that_runs_does_the_clean_up()
    {
        GatewayConnection connection = Connection(IdlePump());
        Assert.Equal(RequestAdmission.Started, connection.TryAccept(Request(1), maxWaiting: 32));
        Assert.Equal(RequestAdmission.Queued, connection.TryAccept(Request(2), maxWaiting: 32));
        Assert.Equal(1, NumberOf(connection.TakeNext(out _)!));

        // A drain is running: the close leaves the clean-up to it.
        Assert.False(connection.Close());
        Assert.True(connection.IsClosed);
        Assert.Equal(RequestAdmission.Closed, connection.TryAccept(Request(3), maxWaiting: 32));

        // The request accepted before the close is still handed out, and only then the clean-up.
        Assert.Equal(2, NumberOf(connection.TakeNext(out bool early)!));
        Assert.False(early);
        Assert.Null(connection.TakeNext(out bool cleanUp));
        Assert.True(cleanUp);

        // Nobody else can claim the clean-up afterwards.
        Assert.False(connection.Close());
    }

    [Fact]
    public void A_close_with_nothing_running_gives_the_clean_up_to_the_caller_once()
    {
        GatewayConnection connection = Connection(IdlePump());
        Assert.True(connection.Close());
        Assert.False(connection.Close());
        Assert.Equal(RequestAdmission.Closed, connection.TryAccept(Request(1), maxWaiting: 32));
    }

    [Fact]
    public async Task Requests_are_handled_one_at_a_time_in_order_and_the_clean_up_comes_after_the_last()
    {
        List<int> log = [];
        TaskCompletionSource firstStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestPump pump = new(
            async (_, request) =>
            {
                firstStarted.TrySetResult();
                await release.Task;
                lock (log)
                {
                    log.Add(NumberOf(request));
                }
            },
            _ =>
            {
                lock (log)
                {
                    log.Add(-1);
                }

                return Task.CompletedTask;
            },
            maxWaiting: 2,
            NullLogger.Instance);
        GatewayConnection connection = Connection(pump);

        Assert.Equal(RequestAdmission.Started, pump.Accept(connection, Request(1)));
        await firstStarted.Task.WaitAsync(s_bound);
        Assert.Equal(RequestAdmission.Queued, pump.Accept(connection, Request(2)));
        Assert.Equal(RequestAdmission.Queued, pump.Accept(connection, Request(3)));
        Assert.Equal(RequestAdmission.Full, pump.Accept(connection, Request(4)));
        pump.Close(connection);
        Assert.Equal(RequestAdmission.Closed, pump.Accept(connection, Request(5)));
        Assert.Equal(1, pump.InFlight);

        release.SetResult();
        await pump.WhenIdleAsync().WaitAsync(s_bound);

        Assert.Equal([1, 2, 3, -1], log);
        Assert.Equal(0, pump.InFlight);
    }

    [Fact]
    public async Task A_request_that_fails_does_not_stop_the_ones_behind_it()
    {
        List<int> handled = [];
        RequestPump pump = new(
            (_, request) =>
            {
                int number = NumberOf(request);
                if (number == 1)
                {
                    throw new InvalidOperationException("boom");
                }

                lock (handled)
                {
                    handled.Add(number);
                }

                return Task.CompletedTask;
            },
            _ => Task.CompletedTask,
            maxWaiting: 32,
            NullLogger.Instance);
        GatewayConnection connection = Connection(pump);

        pump.Accept(connection, Request(1));
        await pump.WhenIdleAsync().WaitAsync(s_bound);
        pump.Accept(connection, Request(2));
        await pump.WhenIdleAsync().WaitAsync(s_bound);

        Assert.Equal([2], handled);
    }

    /// <summary>
    /// Many connections publish as fast as they can while each is closed at a random moment. For every connection:
    /// exactly the accepted requests ran, in the order they were accepted, never two at a time, none after the
    /// clean-up, and the clean-up ran once.
    /// </summary>
    [Fact]
    public async Task A_close_at_a_random_moment_loses_no_accepted_request_and_the_clean_up_is_last()
    {
        const int Connections = 200;
        const int Requests = 300;
        ConcurrentDictionary<string, ConnectionLog> logs = new();
        Random random = new(12345);
        RequestPump pump = new(
            async (connection, request) =>
            {
                ConnectionLog log = logs[connection.ClientId];
                Assert.Equal(1, Interlocked.Increment(ref log.Running));

                // Some requests finish at once and some after a real wait, so the drain both loops and resumes.
                switch (NumberOf(request) % 3)
                {
                    case 1:
                        await Task.Yield();
                        break;
                    case 2:
                        await Task.Delay(1);
                        break;
                }

                lock (log.Events)
                {
                    log.Events.Add(NumberOf(request));
                }

                Interlocked.Decrement(ref log.Running);
            },
            connection =>
            {
                ConnectionLog log = logs[connection.ClientId];
                lock (log.Events)
                {
                    log.Events.Add(ConnectionLog.CleanUp);
                }

                return Task.CompletedTask;
            },
            maxWaiting: 16,
            NullLogger.Instance);

        List<Task> work = [];
        for (int i = 0; i < Connections; i++)
        {
            GatewayConnection connection = Connection(pump, i);
            ConnectionLog log = logs[connection.ClientId] = new ConnectionLog();
            int closeAfter = random.Next(0, 4000);

            // One publisher per connection, like the connection's read path.
            work.Add(Task.Run(() =>
            {
                for (int number = 0; number < Requests; number++)
                {
                    if (pump.Accept(connection, Request(number)) is RequestAdmission.Started or RequestAdmission.Queued)
                    {
                        log.Accepted.Add(number);
                    }
                }
            }));
            work.Add(Task.Run(() =>
            {
                Thread.SpinWait(closeAfter);
                pump.Close(connection);
            }));
        }

        await Task.WhenAll(work).WaitAsync(s_bound);
        await pump.WhenIdleAsync().WaitAsync(s_bound);

        Assert.Equal(0, pump.InFlight);
        foreach (ConnectionLog log in logs.Values)
        {
            Assert.Equal(ConnectionLog.CleanUp, log.Events[^1]);
            Assert.Equal(log.Accepted, log.Events[..^1]);
        }
    }

    private sealed class ConnectionLog
    {
        public const int CleanUp = -1;

        public int Running;

        /// <summary>The requests the pump accepted, in order. Written by the connection's one publisher.</summary>
        public List<int> Accepted { get; } = [];

        /// <summary>What ran, in order: request numbers, and <see cref="CleanUp"/> for the clean-up.</summary>
        public List<int> Events { get; } = [];
    }
}
