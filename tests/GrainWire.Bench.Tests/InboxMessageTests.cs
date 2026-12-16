using System.Text;

namespace GrainWire.Bench.Tests;

public class InboxMessageTests
{
    private static InboxMessage Parse(string json) => InboxMessage.Parse(Encoding.UTF8.GetBytes(json));

    [Fact]
    public void A_snapshot_with_missed_events_stays_a_snapshot()
    {
        // docs/protocol-golden/snapshot-missed.json: the missed events and the members have their own "t", "h" and "status".
        InboxMessage message = Parse("""
            {"t":"$snapshot","room":"chess/abc123","ri":"c1a0","se":"9b21","at":0,"h":1010,"after":1004,"missed":[{"t":"said","h":1005,"d":{"text":"a"}},{"t":"cleared","h":1009}],"gap":true,"d":{"value":3},"members":[{"player":"alice","role":"white","status":"online"},{"player":"bob","status":"reconnecting"}],"you":{"player":"alice","role":"white","status":"online"}}
            """);

        Assert.Equal("$snapshot", message.Type);
        Assert.Equal("chess/abc123", message.Room);
        Assert.Equal("c1a0", message.Ri);
        Assert.Equal(1010, message.H);
        Assert.Equal(1004, message.After);
        Assert.True(message.Gap);
        Assert.Equal(2, message.MissedCount);
        Assert.Equal([1005L, 1009L], message.MissedH);
        Assert.Null(message.Mark);
    }

    [Fact]
    public void A_kept_event_carries_its_history_position_and_incarnation()
    {
        InboxMessage message = Parse("""{"t":"said","room":"chess/abc123","ri":"c1a0","se":"7f30","seq":42,"h":1007,"d":{"ts":99,"pad":"pp"}}""");

        Assert.Equal("said", message.Type);
        Assert.Equal(1007, message.H);
        Assert.Equal("c1a0", message.Ri);
        Assert.Equal("7f30", message.Epoch);
        Assert.Equal(42, message.Seq);
        Assert.Equal(99, message.Ts);
        Assert.Equal(0, message.MissedCount);
    }

    [Fact]
    public void A_mark_is_found_live_and_in_a_catch_up()
    {
        InboxMessage live = Parse("""{"t":"said","room":"bench-kept/r1","ri":"a","se":"b","seq":3,"h":12,"d":{"ts":5,"pad":"p","mark":"alice"}}""");
        InboxMessage caughtUp = Parse("""{"t":"$snapshot","room":"bench-kept/r1","ri":"a","se":"c","at":0,"h":12,"after":10,"missed":[{"t":"said","h":11,"d":{"ts":4,"pad":"p"}},{"t":"said","h":12,"d":{"ts":5,"pad":"p","mark":"alice"}}],"d":{"blob":"ss","events":12}}""");

        Assert.Equal("alice", live.Mark);
        Assert.False(live.MarkInMissed);
        Assert.Equal("alice", caughtUp.Mark);
        Assert.True(caughtUp.MarkInMissed);
        Assert.Equal("$snapshot", caughtUp.Type);
        Assert.Equal(0, caughtUp.Ts);
    }

    [Fact]
    public void A_reply_reads_its_command_and_status()
    {
        InboxMessage ok = Parse("""{"t":"$reply","room":"chess/abc123","cmd":"0b6e","status":"ok","ri":"c1a0","d":{"accepted":true}}""");
        InboxMessage refused = Parse("""{"t":"$reply","room":"chess/abc123","cmd":"0b6f","status":"rejected","d":{"status":"ok"}}""");

        Assert.Equal("$reply", ok.Type);
        Assert.Equal("0b6e", ok.Command);
        Assert.True(ok.Ok);
        Assert.False(refused.Ok);
    }
}
