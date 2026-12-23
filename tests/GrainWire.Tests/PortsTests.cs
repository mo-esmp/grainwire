using GrainWire.Tests.Support;

namespace GrainWire.Tests;

public sealed class PortsTests
{
    [Fact]
    public void Ports_differ_and_are_none_that_an_outgoing_connection_can_get()
    {
        int[] ports = [.. ParallelEnumerable.Range(0, 1000).Select(static _ => Ports.Next())];

        Assert.Equal(ports.Length, ports.Distinct().Count());
        Assert.All(ports, static port => Assert.InRange(port, 1024, 32_767));
    }
}
