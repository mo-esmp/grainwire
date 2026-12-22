using System.Collections.Concurrent;
using GrainWire.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GrainWire.Tests.Support;

/// <summary>
/// A log event a <see cref="LogCapture"/> kept: its text, and the properties a structured log would write, with the
/// template itself (<c>{OriginalFormat}</c>) among them.
/// </summary>
public sealed record LogEntry(string Category, LogLevel Level, EventId Id, string Message, Exception? Exception, IReadOnlyList<KeyValuePair<string, object?>> Properties)
{
    /// <summary>The value of a property, or null when the line has none of that name.</summary>
    public object? Property(string name) => Properties.FirstOrDefault(p => p.Key == name).Value;

    /// <summary>Whether the line names <paramref name="room"/> as <paramref name="ids"/> names rooms.</summary>
    internal bool Names(RoomAddress room, LogIds ids) =>
        Equals(Property("RoomType"), room.Type) && Equals(Property("Room"), ids.Room(room));

    /// <summary>
    /// Everything a log provider could write of the line: its text, the value of each property and the exception's
    /// text. A test looks for an id in it.
    /// </summary>
    public string Everything() =>
        string.Join('\n', [Message, .. Properties.Select(p => $"{p.Key}={p.Value}"), Exception?.ToString() ?? ""]);
}

/// <summary>
/// Keeps the log events of the categories that start with a prefix, at every level, whatever the host's minimum
/// level: a rule for this provider overrides the host's rule for all providers. For tests that tell one cause of an
/// outcome from another by the event a library logs for it.
/// </summary>
public sealed class LogCapture(string categoryPrefix) : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _events = new();

    /// <summary>Adds the capture to a host's services.</summary>
    public void AddTo(IServiceCollection services)
    {
        services.AddSingleton<ILoggerProvider>(this);
        services.Configure<LoggerFilterOptions>(options =>
            options.Rules.Add(new LoggerFilterRule(typeof(LogCapture).FullName, categoryPrefix, LogLevel.Trace, null)));
    }

    /// <summary>The messages of the events with this id, in the order they were logged.</summary>
    public IReadOnlyList<string> Messages(int eventId) => [.. _events.Where(e => e.Id.Id == eventId).Select(e => e.Message)];

    /// <summary>Every event kept, in the order it was logged.</summary>
    public IReadOnlyList<LogEntry> Entries() => [.. _events];

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith(categoryPrefix, StringComparison.Ordinal) ? new Logger(this, categoryName) : NullLoggerInstance;

    public void Dispose()
    {
    }

    private static readonly ILogger NullLoggerInstance = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

    private sealed class Logger(LogCapture capture, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            // A real provider writes the exception out, so one that cannot be written fails here too.
            _ = exception?.ToString();
            IReadOnlyList<KeyValuePair<string, object?>> properties = state is IEnumerable<KeyValuePair<string, object?>> pairs ? [.. pairs] : [];
            capture._events.Enqueue(new LogEntry(category, logLevel, eventId, formatter(state, exception), exception, properties));
        }
    }
}
