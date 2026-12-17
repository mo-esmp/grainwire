using System.Diagnostics.Metrics;

namespace GrainWire.Internal;

/// <summary>
/// Creates instruments, adds to counters and records to histograms so that an exception of a listener never reaches
/// the caller. The listener is the host's own code, the operation it watches is already decided (a room has committed,
/// a request has been answered), and a log line for each measurement would flood the log: so the exception is dropped.
/// Takes the tags as arguments, which allocates nothing with or without a listener.
/// </summary>
internal static class SafeInstruments
{
    /// <summary>
    /// Creates an instrument. .NET tells every listener of a new instrument inside the call that creates it, so a
    /// listener that throws then would otherwise stop the host from starting.
    /// </summary>
    /// <param name="create">Creates the instrument.</param>
    /// <returns>
    /// The instrument, or null when a listener threw: the instrument is in its meter, but the caller cannot get hold
    /// of it, so nothing is measured with it. It is not created a second time, which would show it twice to the
    /// listeners that did not throw. An observable instrument needs no caller, and is observed all the same.
    /// </returns>
    public static TInstrument? Create<TInstrument>(Func<TInstrument> create)
        where TInstrument : Instrument
    {
        try
        {
            return create();
        }
        catch (Exception)
        {
            // See the type's remarks.
            return null;
        }
    }

    /// <summary>Adds to a counter with no tag.</summary>
    public static void Add<T>(Counter<T>? counter, T value)
        where T : struct
    {
        try
        {
            counter?.Add(value);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Adds to a counter with one tag.</summary>
    public static void Add<T>(Counter<T>? counter, T value, KeyValuePair<string, object?> tag)
        where T : struct
    {
        try
        {
            counter?.Add(value, tag);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Adds to a counter with two tags.</summary>
    public static void Add<T>(Counter<T>? counter, T value, KeyValuePair<string, object?> tag1, KeyValuePair<string, object?> tag2)
        where T : struct
    {
        try
        {
            counter?.Add(value, tag1, tag2);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Records to a histogram with one tag.</summary>
    public static void Record<T>(Histogram<T>? histogram, T value, KeyValuePair<string, object?> tag)
        where T : struct
    {
        try
        {
            histogram?.Record(value, tag);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Records to a histogram with two tags.</summary>
    public static void Record<T>(Histogram<T>? histogram, T value, KeyValuePair<string, object?> tag1, KeyValuePair<string, object?> tag2)
        where T : struct
    {
        try
        {
            histogram?.Record(value, tag1, tag2);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }

    /// <summary>Records to a histogram with three tags.</summary>
    public static void Record<T>(Histogram<T>? histogram, T value, KeyValuePair<string, object?> tag1, KeyValuePair<string, object?> tag2, KeyValuePair<string, object?> tag3)
        where T : struct
    {
        try
        {
            histogram?.Record(value, tag1, tag2, tag3);
        }
        catch (Exception)
        {
            // See the type's remarks.
        }
    }
}
