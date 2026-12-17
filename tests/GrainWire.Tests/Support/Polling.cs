namespace GrainWire.Tests.Support;

/// <summary>Waiting in tests, always for a bounded time.</summary>
public static class Polling
{
    /// <summary>Waits until <paramref name="condition"/> holds; fails the test after 15 seconds.</summary>
    public static async Task Until(Func<bool> condition, string what)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for: " + what);
            await Task.Delay(20);
        }
    }
}
