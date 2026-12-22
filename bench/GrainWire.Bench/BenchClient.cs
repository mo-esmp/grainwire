using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace GrainWire.Bench;

/// <summary>A minimal GrainWire client for load generation: joins a room, sends commands, timestamps what arrives.</summary>
public sealed class BenchClient : IAsyncDisposable
{
    private static readonly MqttClientFactory s_factory = new();
    private Link _link;
    private readonly PendingReplies _replies = new();
    private readonly string _clientId = Guid.NewGuid().ToString("N");
    private readonly string _player;
    private readonly Stats _events;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _snapshots = new();
    private readonly ConcurrentDictionary<string, RoomPlace> _places = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<MarkArrival>> _marks = new();
    private readonly DeliveryLedger _kept = new();
    private readonly ConcurrentDictionary<string, long> _keptByRoom = new();
    private long _keptDistinct;
    private long _caughtUp;
    private int _rejoinsWithoutPlace;
    private long _commandCounter;
    private long _said;
    private long _saidDistinct;
    private long _saidDuplicates;
    private long _saidBytes;
    private long _snapshotBytes;
    private readonly SequenceGaps _gaps = new();
    private readonly DeliveryLedger _ledger = new();
    private readonly MqttQualityOfServiceLevel _inboxQos;
    private readonly bool _messagePack;
    private volatile bool _closing;
    private static long s_received;
    private static long s_presence;
    private static int s_dropped;
    private static long s_snapshots;
    private static long s_snapshotBytes;
    private static long s_snapshotGaps;

    /// <summary>Messages received by all clients so far.</summary>
    public static long Received => Interlocked.Read(ref s_received);

    /// <summary>Waits until no client has received anything for a second. Returns how long that took.</summary>
    public static async Task<TimeSpan> WaitForQuietAsync()
    {
        Stopwatch watch = Stopwatch.StartNew();
        long last = Received;
        TimeSpan quietSince = watch.Elapsed;
        while (watch.Elapsed < TimeSpan.FromMinutes(2))
        {
            await Task.Delay(100);
            long now = Received;
            if (now != last)
            {
                last = now;
                quietSince = watch.Elapsed;
            }
            else if (watch.Elapsed - quietSince >= TimeSpan.FromSeconds(1))
            {
                return quietSince;
            }
        }

        return watch.Elapsed;
    }

    /// <summary>Different "$presence" events received by all clients so far; a copy of one a client already had is not counted.</summary>
    public static long PresenceReceived => Interlocked.Read(ref s_presence);

    /// <summary>
    /// Waits for the "$presence" events that all clients together should receive beyond <paramref name="since"/>. The
    /// wait ends when <paramref name="expected"/> have arrived, when none has arrived for <paramref name="quiet"/>, or
    /// after <paramref name="limit"/>; the result says which, so that silence is never read as delivery.
    /// </summary>
    public static async Task<PresenceWait> WaitForPresenceAsync(long since, long expected, TimeSpan quiet, TimeSpan limit)
    {
        Stopwatch watch = Stopwatch.StartNew();
        long last = PresenceReceived - since;
        TimeSpan lastArrival = TimeSpan.Zero;
        while (true)
        {
            long now = PresenceReceived - since;
            if (now != last)
            {
                last = now;
                lastArrival = watch.Elapsed;
            }

            if (now >= expected || watch.Elapsed - lastArrival >= quiet)
            {
                return new PresenceWait(lastArrival, now, expected, TimedOut: false);
            }

            if (watch.Elapsed >= limit)
            {
                return new PresenceWait(watch.Elapsed, now, expected, TimedOut: true);
            }

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Connections that ended although their client had not asked for it, over all clients so far: the server closed
    /// them, or it is gone.
    /// </summary>
    public static int Dropped => Volatile.Read(ref s_dropped);

    /// <param name="player">The player's name; the benchmark's authenticators take it from the user name.</param>
    /// <param name="events">Where the latency of every "said" event is recorded, once: a copy of an event this client already had is not.</param>
    /// <param name="inboxQos">The QoS the inbox is subscribed with, and so delivered at: 0, 1 or 2.</param>
    /// <param name="messagePack">Whether to ask the gateway for MessagePack, and to accept nothing else.</param>
    public BenchClient(string player, Stats events, int inboxQos = 0, bool messagePack = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(inboxQos);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(inboxQos, 2);
        _player = player;
        _inboxQos = (MqttQualityOfServiceLevel)inboxQos;
        _events = events;
        _messagePack = messagePack;
        _link = NewLink();
    }

    /// <summary>One MQTT connection of this client. A drop ends it; the reconnect makes a new one with the same client id.</summary>
    private sealed class Link(IMqttClient client)
    {
        public IMqttClient Client { get; } = client;

        /// <summary>Set before the benchmark aborts the link itself, so that its end is not counted as the server's doing.</summary>
        public volatile bool Aborted;
    }

    /// <summary>A room's place in its history (docs/protocol.md 5.1): the incarnation and the last kept position this client has.</summary>
    private readonly record struct RoomPlace(string? Ri, long H);

    private Link NewLink()
    {
        Link link = new(s_factory.CreateMqttClient());
        link.Client.DisconnectedAsync += e =>
        {
            // A connect that fails also ends here; that one was never a connection. Nor is a link the benchmark aborted.
            if (e.ClientWasConnected && !_closing && !link.Aborted)
            {
                Interlocked.Increment(ref s_dropped);
            }

            return link.Aborted ? Task.CompletedTask : Disconnected?.Invoke() ?? Task.CompletedTask;
        };
        link.Client.ApplicationMessageReceivedAsync += e =>
        {
            long now = Stopwatch.GetTimestamp();
            Interlocked.Increment(ref s_received);
            ReadOnlySequence<byte> payload = e.ApplicationMessage.Payload;
            OnMessage(_messagePack ? MessagePackWire.Parse(payload) : InboxMessage.Parse(payload), now, payload.Length);
            return Task.CompletedTask;
        };
        return link;
    }

    /// <summary>Handles one inbox message. MQTTnet hands one client its messages one at a time.</summary>
    /// <param name="message">What the message says.</param>
    /// <param name="now">When it arrived.</param>
    /// <param name="length">The bytes of its payload on the wire, in the format of the connection.</param>
    private void OnMessage(InboxMessage message, long now, long length)
    {
        if (message.Type == "said")
        {
            Interlocked.Add(ref _saidBytes, length);
        }

        string? type = message.Type, command = message.Command, room = message.Room, epoch = message.Epoch;
        long sentAt = message.Ts, seq = message.Seq;
        if (type == "$reply")
        {
            if (command is not null)
            {
                _replies.Complete(command, message.Ok);
            }
        }
        else if (type == "$snapshot")
        {
            Interlocked.Exchange(ref _snapshotBytes, length);
            Interlocked.Increment(ref s_snapshots);
            Interlocked.Add(ref s_snapshotBytes, length);
            if (message.Gap)
            {
                Interlocked.Increment(ref s_snapshotGaps);
            }

            if (room is not null)
            {
                foreach (long h in message.MissedH)
                {
                    if (_kept.Observe(room, message.Ri, h))
                    {
                        Interlocked.Increment(ref _keptDistinct);
                        Interlocked.Increment(ref _caughtUp);
                        _keptByRoom.AddOrUpdate(room, 1, (_, count) => count + 1);
                    }
                }

                // Rule 3: after the snapshot, the place is its position; a snapshot of another incarnation starts it over.
                _places[room] = _places.TryGetValue(room, out RoomPlace place) && place.Ri == message.Ri
                    ? place with { H = Math.Max(place.H, message.H) }
                    : new RoomPlace(message.Ri, message.H);
                OnMark(message, room, now);
                if (_snapshots.TryGetValue(room, out TaskCompletionSource? joined))
                {
                    joined.TrySetResult();
                }
            }
        }
        else if (type == "said" && message.H > 0 && room is not null)
        {
            // A kept event: told apart by its history position, which also moves the place (rule 5).
            Interlocked.Increment(ref _said);
            _places[room] = _places.TryGetValue(room, out RoomPlace place) && place.Ri == message.Ri
                ? place with { H = Math.Max(place.H, message.H) }
                : new RoomPlace(message.Ri, message.H);
            if (!_kept.Observe(room, message.Ri, message.H))
            {
                Interlocked.Increment(ref _saidDuplicates);
                return;
            }

            Interlocked.Increment(ref _keptDistinct);
            Interlocked.Increment(ref _saidDistinct);
            _keptByRoom.AddOrUpdate(room, 1, (_, count) => count + 1);
            OnMark(message, room, now);
            if (sentAt != 0)
            {
                _events.Record(Stopwatch.GetElapsedTime(sentAt, now));
            }
        }
        else if (type == "said")
        {
            Interlocked.Increment(ref _said);
            if (room is not null && seq > 0)
            {
                _gaps.Observe(room, seq);
                if (!_ledger.Observe(room, epoch, seq))
                {
                    // The same event again: counted as a copy, and not as a delivery or a latency.
                    Interlocked.Increment(ref _saidDuplicates);
                    return;
                }
            }

            Interlocked.Increment(ref _saidDistinct);
            if (sentAt != 0)
            {
                _events.Record(Stopwatch.GetElapsedTime(sentAt, now));
            }
        }
        else if (type == "$presence" && (room is null || seq <= 0 || _ledger.Observe(room, epoch, seq)))
        {
            Interlocked.Increment(ref s_presence);
        }
    }

    private void OnMark(InboxMessage message, string room, long now)
    {
        bool live = message.Mark == _player;
        if ((live || message.MissedMarks.Contains(_player)) && _marks.TryRemove(room, out TaskCompletionSource<MarkArrival>? waiting))
        {
            waiting.TrySetResult(new MarkArrival(now, CaughtUp: !live, TimedOut: false));
        }
    }

    /// <summary>The player this client connects as.</summary>
    public string Name => _player;

    public Func<Task>? Disconnected { get; set; }

    /// <summary>
    /// Ends <paramref name="client"/>'s link without a DISCONNECT packet, as a network that fails does: the server sees
    /// the connection end and nothing else. Disposing an MQTTnet 5 client sends nothing (a test checks it).
    /// </summary>
    public static Task AbortLinkAsync(IMqttClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        client.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>"said" events this client has received, copies included.</summary>
    public long SaidReceived => Interlocked.Read(ref _said);

    /// <summary>Different "said" events this client has received.</summary>
    public long SaidDistinct => Interlocked.Read(ref _saidDistinct);

    /// <summary>"said" events this client received although it already had them.</summary>
    public long SaidDuplicates => Interlocked.Read(ref _saidDuplicates);

    /// <summary>The payload bytes on the wire of the "said" events in <see cref="SaidReceived"/>.</summary>
    public long SaidBytes => Interlocked.Read(ref _saidBytes);

    /// <summary>The size on the wire of the last snapshot this client received; 0 before the first.</summary>
    public long SnapshotBytes => Interlocked.Read(ref _snapshotBytes);

    /// <summary>"said" events this client never saw although later ones of the same room arrived.</summary>
    public long SaidGaps => _gaps.Total;

    /// <summary>Waits until every client has received at least <paramref name="expectedEach"/> "said" events, or the time is up.</summary>
    public static async Task WaitForSaidAsync(IReadOnlyList<BenchClient?> clients, long expectedEach, TimeSpan limit)
    {
        Stopwatch watch = Stopwatch.StartNew();
        while (watch.Elapsed < limit && clients.Any(client => client is null || client.SaidReceived < expectedEach))
        {
            await Task.Delay(100);
        }
    }

    /// <summary>Kept events this client has received, live or in a catch-up, each once.</summary>
    public long KeptDistinct => Interlocked.Read(ref _keptDistinct);

    /// <summary>Kept events of <paramref name="room"/> this client has received, live or in a catch-up, each once.</summary>
    public long KeptIn(string room) => _keptByRoom.TryGetValue(room, out long count) ? count : 0;

    /// <summary>Of <see cref="KeptDistinct"/>, the ones that came in a snapshot's catch-up.</summary>
    public long CaughtUp => Interlocked.Read(ref _caughtUp);

    /// <summary>Joins to a room this client had been in that went without a place in its history, so with no catch-up.</summary>
    public int RejoinsWithoutPlace => Volatile.Read(ref _rejoinsWithoutPlace);

    /// <summary>Snapshots received by all clients so far.</summary>
    public static long SnapshotsReceived => Interlocked.Read(ref s_snapshots);

    /// <summary>The bytes on the wire of every snapshot received by all clients so far.</summary>
    public static long SnapshotBytesReceived => Interlocked.Read(ref s_snapshotBytes);

    /// <summary>Snapshots received by all clients so far that said more was missed than their catch-up carried.</summary>
    public static long SnapshotGaps => Interlocked.Read(ref s_snapshotGaps);

    /// <summary>Connects to the gateway at <paramref name="url"/> and subscribes to the inbox.</summary>
    /// <exception cref="InvalidOperationException">The gateway refused the connection, or did not grant MessagePack to a client that asks for it.</exception>
    public async Task ConnectAsync(string url)
    {
        MqttClientOptions options = new MqttClientOptionsBuilder()
            .WithWebSocketServer(o => o.WithUri(_messagePack ? $"{url}?{MessagePackWire.FormatName}={LoadOptions.MessagePack}" : url))
            .WithProtocolVersion(MqttProtocolVersion.V500)
            .WithClientId(_clientId)
            .WithCredentials(_player, "bench")
            .WithCleanStart(true)
            .WithTimeout(TimeSpan.FromSeconds(60))
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(60))
            .Build();
        MqttClientConnectResult result = await _link.Client.ConnectAsync(options);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
        {
            throw new InvalidOperationException($"Connect refused: {result.ResultCode} {result.ReasonString}");
        }

        // A run that says MessagePack must not measure JSON.
        if (_messagePack && !(result.UserProperties ?? []).Exists(p => p.Name == MessagePackWire.FormatName && p.ValueBuffer.Span.SequenceEqual("msgpack"u8)))
        {
            throw new InvalidOperationException("The gateway did not grant MessagePack: its CONNACK has no user property gw-format with the value msgpack.");
        }

        await _link.Client.SubscribeAsync($"clients/{_clientId}/inbox", _inboxQos);
    }

    /// <summary>
    /// Ends the link without a DISCONNECT, as a network that fails does. It is not counted in <see cref="Dropped"/>, and
    /// what this client was waiting for is not answered on it.
    /// </summary>
    public Task AbortAsync()
    {
        _link.Aborted = true;
        Task aborted = AbortLinkAsync(_link.Client);
        _replies.FailAll();
        return aborted;
    }

    /// <summary>
    /// After <see cref="AbortAsync"/>: connects again to <paramref name="url"/> with the same client id and subscribes
    /// to the inbox. The rooms are not joined again; call <see cref="JoinAsync"/> for each.
    /// </summary>
    /// <exception cref="InvalidOperationException">The gateway refused the connection.</exception>
    public Task ReconnectAsync(string url)
    {
        _link = NewLink();
        return ConnectAsync(url);
    }

    /// <summary>
    /// Joins and waits for the snapshot. A join to a room this client was in names its place in the room's history
    /// (docs/protocol.md 5.1, rule 2), so that the snapshot carries the kept events it missed. Joins to several rooms
    /// can run at once.
    /// </summary>
    /// <exception cref="InvalidOperationException">The join was refused or had no reply.</exception>
    /// <exception cref="TimeoutException">No snapshot came within a minute.</exception>
    public async Task JoinAsync(string room, bool create, int snapshotBytes)
    {
        TaskCompletionSource joined = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _snapshots[room] = joined;
        string body = create ? $",\"create\":true,\"options\":{{\"snapshotBytes\":{snapshotBytes}}}" : "";
        if (_places.TryGetValue(room, out RoomPlace place))
        {
            if (place.H > 0)
            {
                body += $",\"ri\":\"{place.Ri}\",\"h\":{place.H}";
            }
            else
            {
                Interlocked.Increment(ref _rejoinsWithoutPlace);
            }
        }

        if (!await RequestAsync($"rooms/{room}/sys/join", body))
        {
            throw new InvalidOperationException($"{_player} could not join {room}");
        }

        await joined.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// Starts waiting for the kept event marked with this client's player in <paramref name="room"/>, live or in a
    /// catch-up. The wait is registered before this method returns, so call it before the marked command is sent.
    /// </summary>
    public Task<MarkArrival> WaitForMarkAsync(string room, TimeSpan limit)
    {
        TaskCompletionSource<MarkArrival> waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _marks[room] = waiting;
        return Wait();

        async Task<MarkArrival> Wait()
        {
            try
            {
                return await waiting.Task.WaitAsync(limit);
            }
            catch (TimeoutException)
            {
                _marks.TryRemove(new KeyValuePair<string, TaskCompletionSource<MarkArrival>>(room, waiting));
                return new MarkArrival(0, CaughtUp: false, TimedOut: true);
            }
        }
    }

    /// <summary>Sends a "say" command stamped with the current time; returns when the reply arrives.</summary>
    public Task<bool> SayAsync(string room, string pad) =>
        RequestAsync($"rooms/{room}/cmd/say", $",\"d\":{{\"ts\":{Stopwatch.GetTimestamp()},\"pad\":\"{pad}\"}}");

    /// <summary>
    /// Sends the command "fail", which the room's handler throws for; returns when the reply arrives: false when the room
    /// refused it, as it should; true when it accepted it; null when there was no reply in time or the link was aborted.
    /// </summary>
    public Task<bool?> FailAsync(string room) => ReplyAsync($"rooms/{room}/cmd/fail", "");

    /// <summary>
    /// Sends a "say" to a kept room, stamped with the current time and marked for <paramref name="mark"/> when it is
    /// not null; returns when the reply arrives. False when it was refused, had no reply or could not be sent.
    /// </summary>
    public Task<bool> SayKeptAsync(string room, string pad, string? mark) =>
        RequestAsync($"rooms/{room}/cmd/say", mark is null
            ? $",\"d\":{{\"ts\":{Stopwatch.GetTimestamp()},\"pad\":\"{pad}\"}}"
            : $",\"d\":{{\"ts\":{Stopwatch.GetTimestamp()},\"pad\":\"{pad}\",\"mark\":\"{mark}\"}}");

    /// <summary>The requests of this client waiting for their reply now.</summary>
    public int WaitingReplies => _replies.Count;

    /// <summary>Sends a request; true only when the reply accepted it.</summary>
    private async Task<bool> RequestAsync(string topic, string bodyAfterCommandId) => await ReplyAsync(topic, bodyAfterCommandId) == true;

    /// <summary>
    /// Sends a request and returns its reply's "ok"; null when there was no reply in time or the link was aborted under it.
    /// Any other failure, such as a publish on a client that is not connected, is thrown. However it ends, the request no
    /// longer waits for its reply.
    /// </summary>
    private async Task<bool?> ReplyAsync(string topic, string bodyAfterCommandId)
    {
        string command = $"{_clientId[..8]}-{Interlocked.Increment(ref _commandCounter)}";
        Task<bool> waiting = _replies.Add(command);
        byte[] json = Encoding.UTF8.GetBytes($"{{\"cmd\":\"{command}\"{bodyAfterCommandId}}}");
        byte[] payload = _messagePack ? MessagePackWire.FromJson(json) : json;
        Link link = _link;
        try
        {
            await link.Client.PublishAsync(new MqttApplicationMessage { Topic = topic, PayloadSegment = payload, QualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce });
            return await waiting.WaitAsync(TimeSpan.FromSeconds(60));
        }
        catch (Exception e) when (e is TimeoutException || link.Aborted)
        {
            // No reply in time, or the benchmark aborted the link under the request.
            return null;
        }
        finally
        {
            // A reply that came was removed with it; this drops the wait of every request that ended without one.
            _replies.Forget(command);
        }
    }

    public async ValueTask DisposeAsync()
    {
        // First, so that nothing this method does to the connection can be counted as a connection that ended by itself.
        _closing = true;
        Disconnected = null;
        IMqttClient client = _link.Client;
        try
        {
            if (client.IsConnected)
            {
                await client.DisconnectAsync();
            }
        }
        catch
        {
            // The server may already be gone.
        }

        client.Dispose();
    }
}

/// <summary>When a marked kept event reached the player it was marked for.</summary>
/// <param name="Timestamp">The <see cref="Stopwatch"/> timestamp of its arrival; 0 when it timed out.</param>
/// <param name="CaughtUp">True when it came in a snapshot's catch-up rather than live.</param>
/// <param name="TimedOut">True when it did not come within the wait's limit.</param>
public readonly record struct MarkArrival(long Timestamp, bool CaughtUp, bool TimedOut);

/// <summary>How a wait for "$presence" events ended.</summary>
/// <param name="LastArrival">When the last of them arrived, counted from the start of the wait; the whole wait when it timed out.</param>
/// <param name="Arrived">How many arrived, copies not counted.</param>
/// <param name="Expected">How many should have.</param>
/// <param name="TimedOut">True when the wait ended at its limit with events still arriving.</param>
public readonly record struct PresenceWait(TimeSpan LastArrival, long Arrived, long Expected, bool TimedOut)
{
    /// <summary>True when every expected event arrived.</summary>
    public bool Complete => Arrived >= Expected;

    /// <summary>The expected events that did not arrive.</summary>
    public long Missing => Math.Max(0, Expected - Arrived);

    /// <summary>The result in words, for a report line.</summary>
    public override string ToString()
    {
        if (Complete)
        {
            return string.Create(CultureInfo.InvariantCulture, $"all of them arrived, the last {LastArrival.TotalSeconds:F1} s after the last join");
        }

        return TimedOut
            ? string.Create(CultureInfo.InvariantCulture, $"{Arrived:N0} had arrived after {LastArrival.TotalSeconds:F0} s, when the wait ended with {Missing:N0} still missing")
            : string.Create(CultureInfo.InvariantCulture, $"{Arrived:N0} arrived, the last {LastArrival.TotalSeconds:F1} s after the last join, and {Missing:N0} never came");
    }
}

/// <summary>Collects latency samples and reports percentiles.</summary>
public sealed class Stats
{
    private readonly ConcurrentBag<double> _samples = [];

    public void Record(TimeSpan elapsed) => _samples.Add(elapsed.TotalMilliseconds);

    public int Count => _samples.Count;

    public (double P50, double P95, double P99, double Max) Percentiles()
    {
        double[] sorted = [.. _samples];
        if (sorted.Length == 0)
        {
            return (0, 0, 0, 0);
        }

        Array.Sort(sorted);
        double At(double p) => sorted[Math.Min(sorted.Length - 1, (int)(p * sorted.Length))];
        return (At(0.50), At(0.95), At(0.99), sorted[^1]);
    }
}
