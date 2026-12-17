using System.Collections.ObjectModel;
using GrainWire.Server.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace GrainWire.Tests;

/// <summary>
/// The gateway's one queue and one timer that close connections whose token expires, on a fake clock: no
/// connection to MqttWire and no real wait.
/// </summary>
public sealed class ConnectionExpiriesTests : IDisposable
{
    private static readonly RequestPump s_pump = new(static (_, _) => Task.CompletedTask, static _ => Task.CompletedTask, 1, NullLogger.Instance);

    private readonly FakeTimeProvider _time = new();
    private readonly List<GatewayConnection> _closed = [];
    private readonly ConnectionExpiries _expiries;

    public ConnectionExpiriesTests() => _expiries = new ConnectionExpiries(_time, _closed.Add);

    public void Dispose() => _expiries.Dispose();

    /// <summary>A connection whose token expires <paramref name="after"/> from now, admitted.</summary>
    private GatewayConnection Admit(TimeSpan after)
    {
        GatewayConnection connection = New(after);
        _expiries.Add(connection);
        return connection;
    }

    private GatewayConnection New(TimeSpan after) =>
        new(Guid.NewGuid().ToString("N"), new PlayerId("p"), ReadOnlyDictionary<string, string>.Empty, s_pump, 1, (_time.GetUtcNow() + after).UtcTicks);

    /// <summary>The connection ends for another reason, as the gateway's OnClosed sees it.</summary>
    private void End(GatewayConnection connection)
    {
        connection.Close();
        _expiries.Closed();
    }

    [Fact]
    public void A_connection_is_closed_when_its_time_comes_and_not_before()
    {
        GatewayConnection connection = Admit(TimeSpan.FromSeconds(10));

        _time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        Assert.Empty(_closed);

        _time.Advance(TimeSpan.FromTicks(1));
        Assert.Equal([connection], _closed);
        Assert.Equal(0, _expiries.Queued);
        Assert.Null(_time.NextDue);
    }

    [Fact]
    public void A_connection_that_ended_before_its_time_is_skipped()
    {
        GatewayConnection gone = Admit(TimeSpan.FromSeconds(5));
        GatewayConnection stays = Admit(TimeSpan.FromSeconds(10));
        End(gone);

        _time.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal([stays], _closed);
    }

    [Fact]
    public void The_timer_is_armed_again_for_an_earlier_close_time()
    {
        DateTimeOffset start = _time.GetUtcNow();
        GatewayConnection late = Admit(TimeSpan.FromSeconds(60));
        Assert.Equal(start + TimeSpan.FromSeconds(60), _time.NextDue);

        GatewayConnection early = Admit(TimeSpan.FromSeconds(5));
        Assert.Equal(start + TimeSpan.FromSeconds(5), _time.NextDue);

        // A later one does not move it.
        GatewayConnection middle = Admit(TimeSpan.FromSeconds(30));
        Assert.Equal(start + TimeSpan.FromSeconds(5), _time.NextDue);

        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal([early], _closed);
        Assert.Equal(start + TimeSpan.FromSeconds(30), _time.NextDue);

        _time.Advance(TimeSpan.FromSeconds(55));
        Assert.Equal([early, middle, late], _closed);
        Assert.Equal(1, _time.Timers);
    }

    [Fact]
    public void A_close_time_far_ahead_is_reached_in_steps_of_a_day()
    {
        DateTimeOffset start = _time.GetUtcNow();
        GatewayConnection connection = Admit(TimeSpan.FromDays(10));
        Assert.Equal(start + TimeSpan.FromDays(1), _time.NextDue);

        _time.Advance(TimeSpan.FromDays(9));
        Assert.Empty(_closed);
        Assert.Equal(start + TimeSpan.FromDays(10), _time.NextDue);

        _time.Advance(TimeSpan.FromDays(1));
        Assert.Equal([connection], _closed);
    }

    [Fact]
    public void Connections_that_come_due_together_are_all_closed_in_rounds()
    {
        List<GatewayConnection> admitted = [];
        for (int i = 0; i < (ConnectionExpiries.Batch * 2) + 3; i++)
        {
            admitted.Add(Admit(TimeSpan.FromSeconds(1)));
        }

        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(admitted.Count, _closed.Count);
        Assert.Equal(admitted.ToHashSet(), _closed.ToHashSet());
    }

    [Fact]
    public void The_queue_is_rebuilt_under_churn_and_stays_bounded()
    {
        // Long tokens that stay, and many short connections with long tokens that end long before they expire.
        List<GatewayConnection> open = [];
        for (int i = 0; i < 100; i++)
        {
            open.Add(Admit(TimeSpan.FromHours(1)));
        }

        int largest = 0;
        for (int i = 0; i < 20_000; i++)
        {
            End(Admit(TimeSpan.FromHours(1)));
            largest = Math.Max(largest, _expiries.Queued);
        }

        Assert.True(largest <= (2 * open.Count) + ConnectionExpiries.CompactionSlack + 1, $"The queue held {largest} entries.");

        _time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(open.ToHashSet(), _closed.ToHashSet());
        Assert.Equal(open.Count, _closed.Count);
    }

    [Fact]
    public void Connections_that_all_leave_with_none_arriving_leave_no_entries_behind_and_the_timer_disarmed()
    {
        // Week-long tokens, all ended long before they expire, and no connection after them to rebuild the queue.
        List<GatewayConnection> admitted = [];
        for (int i = 0; i < 4_096; i++)
        {
            admitted.Add(Admit(TimeSpan.FromDays(7)));
        }

        int open = admitted.Count;
        foreach (GatewayConnection connection in admitted)
        {
            End(connection);
            open--;
            Assert.True(_expiries.Queued <= (2 * open) + ConnectionExpiries.CompactionSlack, $"The queue held {_expiries.Queued} entries for {open} open connections.");
        }

        Assert.Equal(0, _expiries.Queued);
        Assert.Null(_time.NextDue);

        // The timer stays, disarmed, for the next connection with an expiry, which gets a new queue.
        GatewayConnection next = Admit(TimeSpan.FromSeconds(1));
        Assert.Equal(1, _time.Timers);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([next], _closed);
    }

    [Fact]
    public void The_last_connections_leaving_while_a_round_runs_let_the_queue_go_and_leave_the_timer_disarmed()
    {
        GatewayConnection? other = null;
        ConnectionExpiries? self = null;
        using ConnectionExpiries expiries = self = new(_time, due =>
        {
            // The first connection closed ends, and so does the only other one, while the round still runs.
            _closed.Add(due);
            if (_closed.Count > 1)
            {
                return;
            }

            foreach (GatewayConnection connection in new[] { due, other! })
            {
                connection.Close();
                self!.Closed();
            }
        });
        GatewayConnection first = New(TimeSpan.FromSeconds(1));
        other = New(TimeSpan.FromHours(1));
        expiries.Add(first);
        expiries.Add(other);

        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal([first], _closed);
        Assert.Equal(0, expiries.Queued);
        Assert.Null(_time.NextDue);

        GatewayConnection next = New(TimeSpan.FromSeconds(1));
        expiries.Add(next);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([first, next], _closed);
    }

    [Fact]
    public void Nothing_is_made_until_a_connection_with_an_expiry_is_added()
    {
        Assert.False(_expiries.IsStarted);
        Assert.Equal(0, _time.Timers);

        Admit(TimeSpan.FromMinutes(1));

        Assert.True(_expiries.IsStarted);
        Assert.Equal(1, _time.Timers);
    }

    [Fact]
    public void After_the_gateway_stops_nothing_is_closed_or_added()
    {
        Admit(TimeSpan.FromSeconds(1));
        _expiries.Dispose();
        Admit(TimeSpan.FromSeconds(1));

        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Empty(_closed);
        Assert.Equal(0, _time.Timers);
        Assert.Equal(0, _expiries.Queued);
    }

    [Fact]
    public void No_lock_is_held_while_a_connection_is_closed()
    {
        bool reached = false;
        ConnectionExpiries? self = null;
        using ConnectionExpiries expiries = self = new(_time, _ =>
        {
            // Another thread must get at the queue meanwhile, as a connection that is admitted would. The queue is
            // set before its timer can fire.
            reached = Task.Run(() => self!.Add(New(TimeSpan.FromSeconds(5)))).Wait(TimeSpan.FromSeconds(10));
        });
        expiries.Add(New(TimeSpan.FromSeconds(1)));

        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.True(reached);
        Assert.Equal(1, expiries.Queued);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(5), _time.NextDue);
    }
}
