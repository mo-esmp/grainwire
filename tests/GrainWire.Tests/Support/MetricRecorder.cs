using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace GrainWire.Tests.Support;

/// <summary>One value an instrument reported, with its tags.</summary>
public sealed record Measured(string Instrument, double Value, IReadOnlyDictionary<string, string?> Tags);

/// <summary>
/// Listens to the instruments of one meter that belong to one host: only those whose <c>Meter.Scope</c> is the host's
/// <see cref="IMeterFactory"/>, so that two hosts in one process do not hear each other.
/// </summary>
public sealed class MetricRecorder : IDisposable
{
    private readonly MeterListener _listener = new();
    private readonly List<Measured> _measured = [];
    private readonly HashSet<string> _observable = new(StringComparer.Ordinal);
    private readonly List<string> _published = [];

    public MetricRecorder(IServiceProvider host, string meterName)
    {
        IMeterFactory factory = host.GetRequiredService<IMeterFactory>();
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name != meterName || !ReferenceEquals(instrument.Meter.Scope, factory))
            {
                return;
            }

            lock (_measured)
            {
                _published.Add(instrument.Name);
                if (instrument.IsObservable)
                {
                    _observable.Add(instrument.Name);
                }
            }

            listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<int>((i, value, tags, _) => Add(i, value, tags));
        _listener.SetMeasurementEventCallback<long>((i, value, tags, _) => Add(i, value, tags));
        _listener.SetMeasurementEventCallback<double>((i, value, tags, _) => Add(i, value, tags));
        _listener.Start();
    }

    /// <summary>The names of the instruments of the host's meter that exist, one entry for each.</summary>
    public IReadOnlyList<string> Published
    {
        get
        {
            lock (_measured)
            {
                return [.. _published];
            }
        }
    }

    /// <summary>Asks every observable instrument for its values now. What it reported before is dropped.</summary>
    public void Observe()
    {
        lock (_measured)
        {
            _measured.RemoveAll(m => _observable.Contains(m.Instrument));
        }

        _listener.RecordObservableInstruments();
    }

    /// <summary>Everything the instrument reported, since the last <see cref="Observe"/> for an observable one.</summary>
    public IReadOnlyList<Measured> Of(string instrument)
    {
        lock (_measured)
        {
            return [.. _measured.Where(m => m.Instrument == instrument)];
        }
    }

    /// <summary>The sum of the values of the instrument that carry all the given tags.</summary>
    public double Sum(string instrument, params (string Key, string Value)[] tags) =>
        Of(instrument)
            .Where(m => tags.All(t => m.Tags.TryGetValue(t.Key, out string? value) && value == t.Value))
            .Sum(m => m.Value);

    /// <summary>How many measurements of the instrument carry all the given tags.</summary>
    public int Count(string instrument, params (string Key, string Value)[] tags) =>
        Of(instrument).Count(m => tags.All(t => m.Tags.TryGetValue(t.Key, out string? value) && value == t.Value));

    public void Dispose() => _listener.Dispose();

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        Dictionary<string, string?> copy = new(StringComparer.Ordinal);
        foreach (KeyValuePair<string, object?> tag in tags)
        {
            copy[tag.Key] = tag.Value?.ToString();
        }

        lock (_measured)
        {
            _measured.Add(new Measured(instrument.Name, value, copy));
        }
    }
}
