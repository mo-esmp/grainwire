namespace GrainWire.Bench.Tests;

public class ProcessCountersTests
{
    [Fact]
    public void What_a_phase_used_is_the_difference_between_the_readings_around_it()
    {
        ProcessCounters before = new(CpuMs: 1_000, AllocatedBytes: 50_000_000, Collections: 12, Gen2Collections: 3, PauseMs: 40);
        ProcessCounters after = new(CpuMs: 9_500, AllocatedBytes: 950_000_000, Collections: 57, Gen2Collections: 4, PauseMs: 131.5);

        Assert.Equal(new ProcessCounters(8_500, 900_000_000, 45, 1, 91.5), after - before);
    }

    [Fact]
    public void Two_gateways_together_are_the_sum_of_what_each_used()
    {
        ProcessCounters first = new(4_000, 400_000_000, 20, 1, 30);
        ProcessCounters second = new(4_500, 500_000_000, 25, 0, 61.5);

        Assert.Equal(new ProcessCounters(8_500, 900_000_000, 45, 1, 91.5), first + second);
    }

    [Fact]
    public void Reading_this_process_counts_what_it_allocates_and_never_goes_back()
    {
        ProcessCounters before = ProcessCounters.Current();
        byte[][] blocks = new byte[64][];
        for (int i = 0; i < blocks.Length; i++)
        {
            blocks[i] = new byte[16 * 1024];
        }

        ProcessCounters used = ProcessCounters.Current() - before;
        GC.KeepAlive(blocks);

        // The count is not precise: what a thread has allocated since it last took a block from the heap is not in it yet.
        Assert.True(used.AllocatedBytes >= 32 * 16 * 1024, $"Only {used.AllocatedBytes} of {64 * 16 * 1024} bytes were counted.");
        Assert.True(used.CpuMs >= 0);
        Assert.True(used.Collections >= used.Gen2Collections);
        Assert.True(used.Gen2Collections >= 0);
        Assert.True(used.PauseMs >= 0);
    }
}
