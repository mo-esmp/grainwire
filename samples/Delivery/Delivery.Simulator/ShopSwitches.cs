using System.Collections.Concurrent;

namespace DeliverySample.Simulator;

/// <summary>
/// Which shops a person runs by hand. The simulated till leaves their orders alone, so that the shop's screen in the
/// page, or your own HTTP calls, can answer them.
/// </summary>
public sealed class ShopSwitches
{
    private readonly ConcurrentDictionary<string, bool> _byHand = [];

    /// <summary>True while a person answers for the shop.</summary>
    public bool IsByHand(string shop) => _byHand.ContainsKey(shop);

    /// <summary>Takes a shop over, or gives it back to the simulated till.</summary>
    public void Set(string shop, bool byHand)
    {
        if (byHand)
        {
            _byHand[shop] = true;
        }
        else
        {
            _byHand.TryRemove(shop, out _);
        }
    }
}
