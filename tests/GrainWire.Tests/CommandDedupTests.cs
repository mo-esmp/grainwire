using GrainWire.Internal;
using GrainWire.Storage;

namespace GrainWire.Tests;

/// <summary>The per-player log of remembered commands: what it finds, and what its limits let go.</summary>
public class CommandDedupTests
{
    private static readonly TimeSpan s_window = TimeSpan.FromMinutes(10);
    private static readonly long s_start = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero).UtcTicks;

    [Fact]
    public void A_remembered_command_is_found_with_its_result_and_one_without_a_result_is_found_without_one()
    {
        DedupLog log = new();
        CommandDedup.Remember(log, "a", [1, 2], s_start, capacity: 4, s_window);
        CommandDedup.Remember(log, "b", null, s_start, capacity: 4, s_window);

        Assert.True(CommandDedup.TryFind(log, "a", out byte[]? a));
        Assert.Equal([1, 2], a);
        Assert.True(CommandDedup.TryFind(log, "b", out byte[]? b));
        Assert.Null(b);
        Assert.False(CommandDedup.TryFind(log, "c", out _));
        Assert.Single(log.Results!);
    }

    [Fact]
    public void Beyond_the_capacity_only_commands_older_than_the_window_are_forgotten_and_their_results_with_them()
    {
        DedupLog log = new();
        long old = s_start - s_window.Ticks - 1;
        CommandDedup.Remember(log, "old-1", [1], old, capacity: 2, s_window);
        CommandDedup.Remember(log, "old-2", [2], old, capacity: 2, s_window);
        CommandDedup.Remember(log, "new-1", null, s_start, capacity: 2, s_window);
        CommandDedup.Remember(log, "new-2", null, s_start, capacity: 2, s_window);
        CommandDedup.Remember(log, "new-3", null, s_start, capacity: 2, s_window);

        // Both old ones went, and the new ones stay beyond the capacity: they are inside the window.
        Assert.Equal(["new-1", "new-2", "new-3"], log.CommandIds);
        Assert.Equal(3, log.At.Count);
        Assert.False(CommandDedup.TryFind(log, "old-1", out _));
        Assert.Null(log.Results);
    }

    [Fact]
    public void An_old_command_within_the_capacity_is_kept()
    {
        DedupLog log = new();
        CommandDedup.Remember(log, "old", [7], s_start - (2 * s_window.Ticks), capacity: 2, s_window);
        CommandDedup.Remember(log, "new", null, s_start, capacity: 2, s_window);

        Assert.True(CommandDedup.TryFind(log, "old", out byte[]? result));
        Assert.Equal([7], result);
    }

    [Fact]
    public void Past_sixteen_times_the_capacity_the_oldest_go_even_inside_the_window()
    {
        DedupLog log = new();
        for (int i = 0; i < 40; i++)
        {
            CommandDedup.Remember(log, $"c{i}", [(byte)i], s_start + i, capacity: 2, s_window);
        }

        Assert.Equal(32, log.CommandIds.Count);
        Assert.Equal("c8", log.CommandIds[0]);
        Assert.Equal(s_start + 8, log.At[0]);
        Assert.Equal(32, log.Results!.Count);
        Assert.False(CommandDedup.TryFind(log, "c7", out _));
    }

    [Fact]
    public void Crossing_the_hard_cap_forgets_the_oldest_before_remembering_so_the_lists_never_outgrow_it()
    {
        DedupLog log = new();
        for (int i = 0; i < 32; i++)
        {
            CommandDedup.Remember(log, $"c{i}", [(byte)i], s_start + i, capacity: 2, s_window);
        }

        Assert.Equal(32, log.CommandIds.Capacity);
        Assert.Equal(32, log.At.Capacity);

        CommandDedup.Remember(log, "c32", [32], s_start + 32, capacity: 2, s_window);

        // Appending first would have doubled both arrays to 64 slots before the oldest went.
        Assert.Equal(32, log.CommandIds.Count);
        Assert.Equal(32, log.CommandIds.Capacity);
        Assert.Equal(32, log.At.Capacity);
        Assert.Equal("c1", log.CommandIds[0]);
        Assert.Equal(1, log.First);
        Assert.Equal(32, log.Results!.Count);
        Assert.False(CommandDedup.TryFind(log, "c0", out _));
        Assert.True(CommandDedup.TryFind(log, "c1", out byte[]? oldest));
        Assert.Equal([1], oldest);
        Assert.True(CommandDedup.TryFind(log, "c32", out byte[]? newest));
        Assert.Equal([32], newest);
    }
}
