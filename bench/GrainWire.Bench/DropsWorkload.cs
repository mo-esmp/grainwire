using System.Diagnostics;

namespace GrainWire.Bench;

/// <summary>What one run of a <c>drops</c> pair measured: the counts the pair is compared by, and its own figures.</summary>
public sealed record DropsRunResult(PairReading Reading, IReadOnlyList<Figure> Figures);

/// <summary>
/// One run of a <c>drops</c> pair, against servers already started: players in kept rooms, a command per room every
/// period, and either the drops of the schedule or, in the control, only the marked commands those drops would send.
/// See docs/specs/2026-12-16-drops-benchmark-design.md, section 4.
/// </summary>
public static class DropsWorkload
{
    private const int SnapshotBytes = 256;

    /// <summary>Players that drop and rejoin once before the counters start, in both runs of a pair.</summary>
    private const int WarmUpDrops = 10;
    private static readonly string s_pad = new('p', 64);
    private static readonly TimeSpan s_markLimit = TimeSpan.FromSeconds(60);

    /// <summary>Runs the workload once.</summary>
    /// <param name="options">The setting.</param>
    /// <param name="urls">The two gateways' MQTT endpoints; player <c>p</c> uses <c>urls[p % 2]</c>.</param>
    /// <param name="siloPort">The silo's stats port, with <c>/counters</c> and <c>/grain-calls</c>.</param>
    /// <param name="gatewayPorts">The two gateways' stats ports.</param>
    /// <param name="withDrops">False for the control.</param>
    /// <param name="schedule">The drops, the same in both runs of a pair.</param>
    /// <param name="line">Where the run's lines of the report go.</param>
    /// <exception cref="InvalidOperationException">A player could not connect or join at the start.</exception>
    public static async Task<DropsRunResult> RunAsync(
        DropsOptions options,
        string[] urls,
        int siloPort,
        int[] gatewayPorts,
        bool withDrops,
        IReadOnlyList<PlannedDrop> schedule,
        Action<string> line)
    {
        string run = Guid.NewGuid().ToString("N")[..8];
        int[][] rooms = RoomPlacement.Place(options.Players, options.Members, options.RoomsPerPlayer);
        string[] roomNames = [.. rooms.Select((_, r) => $"bench-kept/d{run}-{r}")];
        List<int>[] roomsOf = [.. Enumerable.Range(0, options.Players).Select(_ => new List<int>())];
        for (int r = 0; r < rooms.Length; r++)
        {
            foreach (int player in rooms[r])
            {
                roomsOf[player].Add(r);
            }
        }

        line($"## {(withDrops ? "With drops" : "Control")}: {options.Players:N0} players in {options.RoomsPerPlayer} room(s) of {options.Members}, "
            + $"{rooms.Length:N0} rooms, a command per room every {options.PeriodMs} ms for {options.Seconds} s"
            + (withDrops ? $", {schedule.Count:N0} drops of {options.DropSeconds} s" : ", no drops"));

        Stats delivery = new();
        BenchClient[] clients = [.. Enumerable.Range(0, options.Players).Select(p => new BenchClient($"d{run}-{p}", delivery))];
        int[] away = new int[options.Players];   // 1 while a player is dropped or rejoining: it sends nothing
        try
        {
            Stopwatch setup = Stopwatch.StartNew();
            ParallelOptions parallel = new() { MaxDegreeOfParallelism = 64 };
            await Parallel.ForAsync(0, options.Players, parallel, async (p, _) => await clients[p].ConnectAsync(urls[p % 2]));
            await Parallel.ForAsync(0, rooms.Length, parallel, async (r, _) => await clients[rooms[r][0]].JoinAsync(roomNames[r], create: true, SnapshotBytes));
            await Parallel.ForAsync(0, options.Players, parallel, async (p, _) =>
            {
                foreach (int r in roomsOf[p].Where(r => rooms[r][0] != p))
                {
                    await clients[p].JoinAsync(roomNames[r], create: false, snapshotBytes: 0);
                }
            });
            line($"- Setup: {options.Players:N0} connections and {rooms.Length:N0} rooms in {setup.Elapsed.TotalSeconds:F1} s");

            // Both runs of a pair drop and rejoin a few players who are not in the schedule before the counters start, so
            // that the code of a drop and a rejoin is compiled in both, and the drop run is not charged for it.
            long[] accepted = new long[rooms.Length];
            HashSet<int> scheduled = [.. schedule.Select(drop => drop.Player)];
            int[] warmUp = [.. Enumerable.Range(0, options.Players).Where(p => !scheduled.Contains(p)).Take(WarmUpDrops)];
            // A kept event first, in every room of a player who warms up, so that its rejoin names a place and the room
            // renders a catch-up. Its own events must have arrived before it drops, or it would have no place to name.
            await Task.WhenAll(warmUp.SelectMany(p => roomsOf[p].Select(async r =>
            {
                if (await clients[p].SayKeptAsync(roomNames[r], s_pad, mark: null))
                {
                    Interlocked.Increment(ref accepted[r]);
                }
            })));
            await BenchClient.WaitForQuietAsync();
            await Task.WhenAll(warmUp.Select(async p =>
            {
                await clients[p].AbortAsync();
                await Task.Delay(TimeSpan.FromSeconds(1));
                await clients[p].ReconnectAsync(urls[p % 2]);
                await Task.WhenAll(roomsOf[p].Select(r => clients[p].JoinAsync(roomNames[r], create: false, snapshotBytes: 0)));
            }));

            // The joins' presence events are still on their way: the counters start once they are in.
            await BenchClient.WaitForQuietAsync();

            Stats requests = new();
            Stats rejoins = new();
            Stats marks = new();
            int failed = 0, rejoinsFailed = 0, marksTimedOut = 0, marksUnsent = 0, marksCaughtUp = 0, marksArrived = 0;
            int droppedBefore = BenchClient.Dropped;
            long presenceBefore = BenchClient.PresenceReceived;
            long snapshotsBefore = BenchClient.SnapshotsReceived;
            long snapshotBytesBefore = BenchClient.SnapshotBytesReceived;
            long caughtUpBefore = clients.Sum(client => client.CaughtUp);
            int withoutPlaceBefore = clients.Sum(client => client.RejoinsWithoutPlace);
            ProcessCounters siloBefore = await ProcessCounters.ReadAsync(siloPort);
            ProcessCounters gatewaysBefore = await ProcessCounters.ReadAsync(gatewayPorts[0]) + await ProcessCounters.ReadAsync(gatewayPorts[1]);
            GrainCalls callsBefore = await GrainCalls.ReadAsync(siloPort);
            Stopwatch clock = Stopwatch.StartNew();
            TimeSpan end = TimeSpan.FromSeconds(options.Seconds);

            // A connected member of room r sends for it: one on the other gateway than avoid's when there is one.
            int? Sender(int r, int turn, int avoid)
            {
                int[] members = rooms[r];
                int? any = null;
                for (int i = 0; i < members.Length; i++)
                {
                    int member = members[(turn + i) % members.Length];
                    if (member == avoid || Volatile.Read(ref away[member]) == 1)
                    {
                        continue;
                    }

                    if (avoid < 0 || member % 2 != avoid % 2)
                    {
                        return member;
                    }

                    any ??= member;
                }

                return any;
            }

            async Task SayAsync(int r, int sender, string? mark)
            {
                long started = Stopwatch.GetTimestamp();
                if (await clients[sender].SayKeptAsync(roomNames[r], s_pad, mark))
                {
                    requests.Record(Stopwatch.GetElapsedTime(started));
                    Interlocked.Increment(ref accepted[r]);
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }
            }

            List<Task> tasks = [];
            for (int r = 0; r < rooms.Length; r++)
            {
                int room = r;
                tasks.Add(Task.Run(async () =>
                {
                    // Commands keep to a timetable, so that a slow reply makes the next command earlier, not the rate lower.
                    TimeSpan next = TimeSpan.FromMilliseconds(Random.Shared.Next(options.PeriodMs));
                    int turn = 0;
                    while (next < end)
                    {
                        TimeSpan wait = next - clock.Elapsed;
                        if (wait > TimeSpan.Zero)
                        {
                            await Task.Delay(wait);
                        }

                        if (Sender(room, turn++, avoid: -1) is int sender)
                        {
                            await SayAsync(room, sender, mark: null);
                        }

                        next += TimeSpan.FromMilliseconds(options.PeriodMs);
                    }
                }));
            }

            foreach (PlannedDrop drop in schedule)
            {
                tasks.Add(Task.Run(async () =>
                {
                    int p = drop.Player;
                    BenchClient client = clients[p];
                    TimeSpan wait = drop.At - clock.Elapsed;
                    if (wait > TimeSpan.Zero)
                    {
                        await Task.Delay(wait);
                    }

                    if (withDrops)
                    {
                        Volatile.Write(ref away[p], 1);
                        await client.AbortAsync();
                    }

                    await Task.Delay(TimeSpan.FromSeconds(options.DropSeconds));
                    long reconnecting = Stopwatch.GetTimestamp();
                    List<Task<MarkArrival>> arrivals = [];
                    try
                    {
                        if (withDrops)
                        {
                            await client.ReconnectAsync(urls[p % 2]);
                        }

                        // Sent as soon as the reconnect is accepted, by a member that is connected: the first live event.
                        // A room whose other members are all away at that moment gets no mark, and is not waited for.
                        List<Task> sent = [];
                        foreach (int r in roomsOf[p])
                        {
                            if (Sender(r, turn: 0, avoid: p) is int sender)
                            {
                                arrivals.Add(client.WaitForMarkAsync(roomNames[r], s_markLimit));
                                sent.Add(SayAsync(r, sender, mark: client.Name));
                            }
                            else
                            {
                                Interlocked.Increment(ref marksUnsent);
                            }
                        }

                        if (withDrops)
                        {
                            await Task.WhenAll(roomsOf[p].Select(r => client.JoinAsync(roomNames[r], create: false, snapshotBytes: 0)));
                            rejoins.Record(Stopwatch.GetElapsedTime(reconnecting));
                            Volatile.Write(ref away[p], 0);
                        }

                        await Task.WhenAll(sent);
                    }
                    catch (Exception e) when (e is InvalidOperationException or TimeoutException or MQTTnet.Exceptions.MqttCommunicationException)
                    {
                        // Counted, not retried: the player stays away for the rest of the run.
                        Interlocked.Increment(ref rejoinsFailed);
                    }

                    long latest = 0;
                    foreach (MarkArrival arrival in await Task.WhenAll(arrivals))
                    {
                        if (arrival.TimedOut)
                        {
                            Interlocked.Increment(ref marksTimedOut);
                            continue;
                        }

                        Interlocked.Increment(ref marksArrived);
                        if (arrival.CaughtUp)
                        {
                            Interlocked.Increment(ref marksCaughtUp);
                        }

                        latest = Math.Max(latest, arrival.Timestamp);
                    }

                    if (latest != 0)
                    {
                        marks.Record(Stopwatch.GetElapsedTime(reconnecting, latest));
                    }
                }));
            }

            TimeSpan left = end - clock.Elapsed;
            if (left > TimeSpan.Zero)
            {
                await Task.Delay(left);
            }

            // Read at the declared end, so that both runs of a pair cover the same span.
            ProcessCounters silo = await ProcessCounters.ReadAsync(siloPort) - siloBefore;
            ProcessCounters gateways = await ProcessCounters.ReadAsync(gatewayPorts[0]) + await ProcessCounters.ReadAsync(gatewayPorts[1]) - gatewaysBefore;
            GrainCalls calls = await GrainCalls.ReadAsync(siloPort) - callsBefore;
            long presence = BenchClient.PresenceReceived - presenceBefore;
            long snapshots = BenchClient.SnapshotsReceived - snapshotsBefore;
            long snapshotBytes = BenchClient.SnapshotBytesReceived - snapshotBytesBefore;
            double window = clock.Elapsed.TotalSeconds;

            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromMinutes(3));
            await BenchClient.WaitForQuietAsync();

            // Every accepted command of a room is one kept event for each of its members.
            long expected = Enumerable.Range(0, rooms.Length).Sum(r => rooms[r].Length * Interlocked.Read(ref accepted[r]));
            long lost = DropCost.Lost(Enumerable.Range(0, options.Players)
                .SelectMany(p => roomsOf[p].Select(r => (Owed: Interlocked.Read(ref accepted[r]), Received: clients[p].KeptIn(roomNames[r])))));

            long caughtUp = clients.Sum(client => client.CaughtUp) - caughtUpBefore;
            int withoutPlace = clients.Sum(client => client.RejoinsWithoutPlace) - withoutPlaceBefore;
            int ended = BenchClient.Dropped - droppedBefore;
            int drops = withDrops ? schedule.Count : 0;
            (double P50, double P95, double P99, double Max) requestTimes = requests.Percentiles();
            (double P50, double P95, double P99, double Max) deliveryTimes = delivery.Percentiles();
            (double P50, double P95, double P99, double Max) rejoinTimes = rejoins.Percentiles();
            (double P50, double P95, double P99, double Max) markTimes = marks.Percentiles();

            line($"- Commands: {requests.Count:N0} accepted ({requests.Count / (double)options.Seconds:F0}/s), {failed:N0} failed");
            line($"- Request to reply: p50 {requestTimes.P50:F1} ms, p95 {requestTimes.P95:F1} ms, p99 {requestTimes.P99:F1} ms; command to event: p50 {deliveryTimes.P50:F1} ms, p95 {deliveryTimes.P95:F1} ms, p99 {deliveryTimes.P99:F1} ms");
            line($"- Kept events: {expected:N0} owed to members, {caughtUp:N0} came in a catch-up, {lost:N0} never came");
            line($"- In the window ({window:F1} s): {calls.Total:N0} room calls ({string.Join(", ", calls.ByMethod.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value:N0}"))}), "
                + $"{presence:N0} presence events, {snapshots:N0} snapshots ({snapshotBytes / 1024.0:F0} KB)");
            line($"- Silo: CPU {silo.CpuMs / 1000:F2} s, {silo.AllocatedBytes / 1024.0 / 1024.0:F1} MB allocated; gateways: CPU {gateways.CpuMs / 1000:F2} s, {gateways.AllocatedBytes / 1024.0 / 1024.0:F1} MB allocated");
            if (withDrops)
            {
                line($"- Drops: {drops:N0}; rejoins failed {rejoinsFailed}, without a place {withoutPlace}; reconnect to all rooms rejoined (the last join's reply, which follows its snapshot): p50 {rejoinTimes.P50:F0} ms, p95 {rejoinTimes.P95:F0} ms, p99 {rejoinTimes.P99:F0} ms, max {rejoinTimes.Max:F0} ms");
            }

            line($"- Reconnect to the marked event: p50 {markTimes.P50:F0} ms, p95 {markTimes.P95:F0} ms, p99 {markTimes.P99:F0} ms, max {markTimes.Max:F0} ms; {marksArrived:N0} arrived ({marksCaughtUp:N0} in a catch-up), {marksTimedOut} timed out, {marksUnsent} not sent (no other member connected)");
            line($"- Connections the server ended: {ended}");
            line("");

            List<Figure> figures =
            [
                new("Drops made", drops, "N0"),
                new("Commands per second", requests.Count / (double)options.Seconds, "F0"),
                new("Commands failed", failed, "N0"),
                new("Rejoins failed", rejoinsFailed, "N0"),
                new("Rejoins without a place", withoutPlace, "N0"),
                new("Connections ended", ended, "N0"),
                new("Marks timed out", marksTimedOut, "N0"),
                new("Marks not sent", marksUnsent, "N0"),
                new("Marks in a catch-up (%)", marksArrived == 0 ? 0 : 100.0 * marksCaughtUp / marksArrived),
            ];
            AddLatency(figures, "Request to reply", requestTimes);
            AddLatency(figures, "Command to event", deliveryTimes);
            if (withDrops)
            {
                AddLatency(figures, "Reconnect to rejoined", rejoinTimes);
            }

            AddLatency(figures, "Reconnect to marked event", markTimes);
            figures.Add(new Figure("Silo CPU (s)", silo.CpuMs / 1000, "F2"));
            figures.Add(new Figure("Gateways CPU (s)", gateways.CpuMs / 1000, "F2"));
            return new DropsRunResult(new PairReading(drops, calls, presence, snapshots, snapshotBytes, caughtUp, lost, silo, gateways), figures);
        }
        finally
        {
            await Parallel.ForEachAsync(clients, new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (client, _) => await client.DisposeAsync());
        }
    }

    private static void AddLatency(List<Figure> figures, string name, (double P50, double P95, double P99, double Max) latency)
    {
        figures.Add(new Figure($"{name} p50 (ms)", latency.P50));
        figures.Add(new Figure($"{name} p95 (ms)", latency.P95));
        figures.Add(new Figure($"{name} p99 (ms)", latency.P99));
        figures.Add(new Figure($"{name} max (ms)", latency.Max, "F0"));
    }
}
