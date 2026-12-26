namespace DeliverySample.Simulator;

/// <summary>The names of the simulated people. They are made up.</summary>
public static class People
{
    /// <summary>The couriers, in the order they come on duty.</summary>
    public static IReadOnlyList<string> Couriers { get; } =
        ["ben", "noor", "daan", "lena", "sami", "iris", "milan", "yara", "tess", "omar", "femke", "jonas", "rosa", "kai", "nina", "teun"];

    /// <summary>The customers.</summary>
    public static IReadOnlyList<string> Customers { get; } =
        ["guest-mila", "guest-bram", "guest-zoe", "guest-finn", "guest-eva", "guest-kofi", "guest-lotte", "guest-ravi", "guest-anna", "guest-theo"];
}
