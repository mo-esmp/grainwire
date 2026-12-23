namespace DeliverySample.Simulator;

/// <summary>How many people the simulated city has, and how fast they are.</summary>
public sealed class SimulatorOptions
{
    /// <summary>How many times faster than a real one the city runs.</summary>
    public double Pace { get; set; } = 6;

    /// <summary>How many couriers are on duty.</summary>
    public int Couriers { get; set; } = 9;

    /// <summary>How many customers keep ordering.</summary>
    public int Customers { get; set; } = 7;
}
