namespace GrainWire;

/// <summary>
/// How much of a room type's kept events (<c>Broadcast(..., keep: true)</c>) stays readable. A room type that keeps
/// no event is not affected by these settings.
/// </summary>
public sealed class RoomHistoryOptions
{
    private int _maxEvents = 1000;
    private long _maxBytes = 1024 * 1024;
    private TimeSpan? _maxAge;

    /// <summary>
    /// The newest this many kept events can be read. Default 1,000.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxEvents
    {
        get => _maxEvents;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxEvents = value;
        }
    }

    /// <summary>
    /// The payload bytes kept. When the total is above it, the oldest stored block of events goes, so up to one block
    /// (64 events or 16 KiB) more than this can be held. The newest stored block always stays, so a limit below the
    /// size of a block keeps that block and the events after it. Default 1 MiB.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public long MaxBytes
    {
        get => _maxBytes;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxBytes = value;
        }
    }

    /// <summary>
    /// A kept event older than this cannot be read, and is deleted with its block. Null (default) sets no age limit.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is zero or negative.</exception>
    public TimeSpan? MaxAge
    {
        get => _maxAge;
        set
        {
            if (value is { } age)
            {
                ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(age, TimeSpan.Zero);
            }

            _maxAge = value;
        }
    }
}
