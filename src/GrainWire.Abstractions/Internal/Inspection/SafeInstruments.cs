using System.Diagnostics.Metrics;

namespace GrainWire.Internal;

/// <summary>
/// Adds to counters and records to histograms so that an exception of a listener never reaches the caller. The
/// listener is the host's own code, the operation it watches is already decided (a room has committed, a request
/// has been answered), and a log line for each measurement would flood the log: so the exception is dropped.
/// Takes the tags as arguments, which allocates nothing with or without a listener.
/// </summary>
internal static class SafeInstruments
{
    /// <summary>Adds to a counter with one tag.</summary>
    public static void Add<T>(Counter<T> counter, T value, KeyValuePair<string, object?> tag)
        where T : struct
    {
        try
        {
            counter.Add(value, tag);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Adds to a counter with two tags.</summary>
    public static void Add<T>(Counter<T> counter, T value, KeyValuePair<string, object?> tag1, KeyValuePair<string, object?> tag2)
        where T : struct
    {
        try
        {
            counter.Add(value, tag1, tag2);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Records to a histogram with one tag.</summary>
    public static void Record<T>(Histogram<T> histogram, T value, KeyValuePair<string, object?> tag)
        where T : struct
    {
        try
        {
            histogram.Record(value, tag);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Records to a histogram with two tags.</summary>
    public static void Record<T>(Histogram<T> histogram, T value, KeyValuePair<string, object?> tag1, KeyValuePair<string, object?> tag2)
        where T : struct
    {
        try
        {
            histogram.Record(value, tag1, tag2);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Records to a histogram with three tags.</summary>
    public static void Record<T>(Histogram<T> histogram, T value, KeyValuePair<string, object?> tag1, KeyValuePair<string, object?> tag2, KeyValuePair<string, object?> tag3)
        where T : struct
    {
        try
        {
            histogram.Record(value, tag1, tag2, tag3);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }
}
