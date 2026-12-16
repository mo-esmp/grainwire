namespace GrainWire.Bench.Tests;

public class DeliveryLedgerTests
{
    [Fact]
    public void The_same_event_twice_is_one_delivery_and_one_copy()
    {
        DeliveryLedger ledger = new();

        Assert.True(ledger.Observe("bench/a", "e1", 7));
        Assert.True(ledger.Observe("bench/a", "e1", 8));
        Assert.False(ledger.Observe("bench/a", "e1", 8));
        Assert.False(ledger.Observe("bench/a", "e1", 7));
    }

    [Fact]
    public void An_event_that_arrives_early_or_late_is_counted_once()
    {
        DeliveryLedger ledger = new();

        Assert.True(ledger.Observe("bench/a", "e1", 10));
        Assert.True(ledger.Observe("bench/a", "e1", 13));   // ahead: 11 and 12 have not arrived
        Assert.False(ledger.Observe("bench/a", "e1", 13));
        Assert.True(ledger.Observe("bench/a", "e1", 11));
        Assert.True(ledger.Observe("bench/a", "e1", 12));   // closes the gap; 13 is now in order
        Assert.False(ledger.Observe("bench/a", "e1", 13));
        Assert.True(ledger.Observe("bench/a", "e1", 14));
        Assert.True(ledger.Observe("bench/a", "e1", 9));    // before the first one this client saw
        Assert.False(ledger.Observe("bench/a", "e1", 9));
    }

    [Fact]
    public void An_event_that_never_arrives_does_not_hide_a_copy_of_a_later_one()
    {
        DeliveryLedger ledger = new();

        Assert.True(ledger.Observe("bench/a", "e1", 1));
        Assert.True(ledger.Observe("bench/a", "e1", 3));
        Assert.True(ledger.Observe("bench/a", "e1", 4));
        Assert.False(ledger.Observe("bench/a", "e1", 4));
        Assert.False(ledger.Observe("bench/a", "e1", 3));
    }

    [Fact]
    public void The_same_number_in_another_room_or_another_epoch_is_another_event()
    {
        DeliveryLedger ledger = new();

        Assert.True(ledger.Observe("bench/a", "e1", 5));
        Assert.True(ledger.Observe("bench/b", "e1", 5));
        Assert.True(ledger.Observe("bench/a", "e2", 5));
        Assert.True(ledger.Observe("bench/a", null, 5));
        Assert.False(ledger.Observe("bench/a", "e2", 5));
    }

    [Fact]
    public void Two_copies_at_one_recipient_do_not_make_up_for_none_at_another()
    {
        // One event for two recipients: the first received it twice, the second never.
        DeliveryTally tally = DeliveryTally.Of([(Expected: 1, Distinct: 1, Duplicates: 1), (Expected: 1, Distinct: 0, Duplicates: 0)]);

        Assert.Equal(new DeliveryTally(Expected: 2, Distinct: 1, Missing: 1, Duplicates: 1, Unexpected: 0), tally);
    }

    [Fact]
    public void An_event_nobody_expected_is_reported_and_does_not_hide_a_missing_one()
    {
        // The first recipient had the event of a command whose sender never had an answer; the second lacks one.
        DeliveryTally tally = DeliveryTally.Of([(Expected: 3, Distinct: 4, Duplicates: 0), (Expected: 3, Distinct: 2, Duplicates: 0)]);

        Assert.Equal(new DeliveryTally(Expected: 6, Distinct: 6, Missing: 1, Duplicates: 0, Unexpected: 1), tally);
        Assert.Equal("5 of 6 deliveries arrived, 1 missing, 0 duplicates, 1 not expected", tally.ToString());
    }

    [Fact]
    public void A_complete_delivery_says_so_in_one_line()
    {
        DeliveryTally tally = DeliveryTally.Of([(Expected: 2, Distinct: 2, Duplicates: 0), (Expected: 2, Distinct: 2, Duplicates: 0)]);

        Assert.Equal("4 of 4 deliveries arrived, 0 missing, 0 duplicates", tally.ToString());
    }

    [Fact]
    public void A_kept_event_seen_live_and_again_in_a_catch_up_counts_once()
    {
        // Kept events are told apart by room, incarnation and history position.
        DeliveryLedger ledger = new();

        Assert.True(ledger.Observe("bench-kept/a", "ri1", 20));    // live, while the join was in flight
        Assert.True(ledger.Observe("bench-kept/a", "ri1", 18));    // the catch-up, older first
        Assert.True(ledger.Observe("bench-kept/a", "ri1", 19));
        Assert.False(ledger.Observe("bench-kept/a", "ri1", 20));   // and the live one again
    }
}
