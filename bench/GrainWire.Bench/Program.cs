using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using GrainWire;
using GrainWire.Bench;
#if DASHBOARD
using GrainWire.Dashboard;
#endif
using GrainWire.Server;

// GrainWire benchmark. See docs/benchmarks.md.
//
//   dotnet run -c Release --project bench/GrainWire.Bench -- run [--rooms 5000] [--members 1000] [--seconds 30] [--out docs/benchmarks-latest.md]
//       [--runs 1] [--only small|big] [--rate 1] [--inbox-qos 0] [--max-outgoing-queue <n>] [--max-outgoing-bytes <n>]
//       [--look] [--failing] [--gcdump <directory>]
//
// "run" starts three processes of this same program (one Orleans silo and two standalone gateways), drives them
// with real MQTT clients over WebSockets, and prints the results. "silo" and "gateway" are those processes.
// --runs repeats the workloads, each time in fresh processes, and ends with every run's figures and their medians.
// --only runs one of the two workloads. --rate multiplies the command rate of "many small rooms". --inbox-qos is the
// QoS every client subscribes to its inbox with. The two --max-outgoing options set the gateways' limits of that name.
// --look has someone look at the rooms: the first gateway maps the dashboard (AllowAnonymousAccess), and while the
// commands run the benchmark asks it two questions, GET /grainwire/api/v1/rooms (the list, in the API's default order
// and limit) and GET /grainwire/api/v1/rooms/bench/<id> (one room), one of each at a time, each 2 s after its last was
// answered or failed. It does not ask for the overview or the problems, nor load the page. The room is the first of
// "many small rooms" (its two players send commands like every other's), and the big room itself. It needs a build
// with the dashboard (src/GrainWire.Dashboard); older versions refuse it.
// --failing has every room's first player also send the command "fail" every 2 s while the commands run; the room's
// handler throws, so the silo records a problem each time. Those commands are counted apart (refused, without a reply,
// accepted) and are not in the latencies.
// --gcdump dumps the silo's heap at the end of every run, after its last workload (dotnet-gcdump must be installed),
// to silo[-failing][-look][-gc-adaptation-off]-run<n>.gcdump, with its report beside it as .txt; gc-adaptation-off when
// DOTNET_GCDynamicAdaptationMode=0 is in the environment, which the servers inherit. It counts the problems kept
// (GrainWire.Internal.RoomProblem) and their own bytes, read from the dump. Their strings are counted as System.String,
// which the dump does not attribute to them, so beside the count it prints an upper bound: every character a problem may hold and a
// string's header for each of its string fields, from RoomProblem itself.
//
//   dotnet run -c Release --project bench/GrainWire.Bench -- idle [--connections 3000] [--factor 4] [--rooms-per-connection 1] [--inbox-qos 0] [--churn-wait 25]
//       [--out <file>] [--gcdump <directory> [--gcdump-state 2]]
//
// "idle" measures what an idle connection costs the gateways, as the slope between two connection counts, each in
// fresh processes. With --gcdump it also dumps the first gateway's heap (dotnet-gcdump must be installed) and attributes
// the bytes to their owners: in state 2, or in the state --gcdump-state names (2, 3 or 4, after that state's sample).
// The files are gateway-<connections>-state<n>.gcdump and .txt, so the dumps of several states fit in one directory.
// --churn-wait is how many seconds after everyone has gone state 4 is sampled. See docs/specs/2026-11-19-grainwire-on-mqttwire-design.md, section 6.
//
//   dotnet run -c Release --project bench/GrainWire.Bench -- drops [--players 2000] [--members 2] [--rooms-per-player 1] [--drop-seconds 5]
//       [--drop-fraction 0.1] [--seconds 60] [--period-ms 5000] [--runs 3] [--gc-adaptation-off] [--out <file>]
//
// "drops" measures what a dropped connection costs: players in kept rooms, of whom --drop-fraction drop their link once
// each for --drop-seconds and rejoin, against a control run without drops, both in fresh processes; --runs pairs.
// --gc-adaptation-off starts the servers with DOTNET_GCDynamicAdaptationMode=0, for bytes allocated. See
// docs/specs/2026-12-16-drops-benchmark-design.md.
//
//   dotnet run -c Release --project bench/GrainWire.Bench -- floor-run [--connections 3000] [--factor 4] [--tls] [--out <file>]
//
// "floor-run" measures the same idle connections against a bare WebSocket endpoint, the "floor" mode.

string mode = args.Length > 0 ? args[0] : "run";
int Arg(string name, int fallback) => Array.IndexOf(args, name) is int i and >= 0 && i + 1 < args.Length ? int.Parse(args[i + 1]) : fallback;
string? Text(string name) => Array.IndexOf(args, name) is int i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
bool Flag(string name) => Array.IndexOf(args, name) >= 0;
double Real(string name, double fallback) => Text(name) is string value ? double.Parse(value, CultureInfo.InvariantCulture) : fallback;

return mode switch
{
    "silo" => await RunSilo(Arg("--http", 0), Arg("--silo-port", 0), Arg("--gateway-port", 0), Flag("--count-grain-calls")),
    "gateway" => await RunGateway(Arg("--http", 0), Arg("--gateway-port", 0), Flag("--claims"), Arg("--max-outgoing-queue", 0), Arg("--max-outgoing-bytes", 0), Flag("--dashboard")),
    "run" => await RunBenchmark(LoadOptions.FromArguments(args), Text("--out")),
    "idle" => await RunIdle(Arg("--connections", 3000), Arg("--factor", 4), Arg("--rooms-per-connection", 1), Arg("--inbox-qos", 0), Arg("--churn-wait", IdleSetup.DefaultChurnWaitSeconds), Text("--out"), Text("--gcdump"), Arg("--gcdump-state", 2)),
    "floor" => await RunFloor(Arg("--http", 0), Flag("--tls")),
    "drops" => await RunDrops(new DropsOptions(Arg("--players", 2000), Arg("--members", 2), Arg("--rooms-per-player", 1), Arg("--drop-seconds", 5),
        Real("--drop-fraction", 0.1), Arg("--seconds", 60), Arg("--period-ms", 5000), Arg("--runs", 3), Flag("--gc-adaptation-off"), Text("--out"))),
    "floor-run" => await RunFloorBenchmark(Arg("--connections", 3000), Arg("--factor", 4), Flag("--tls"), Text("--out")),
    _ => Fail($"Unknown mode '{mode}'. Use: run | idle | floor-run | silo | gateway | floor."),
};

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}

// ---------------------------------------------------------------- the server processes

static WebApplicationBuilder NewBuilder(int http)
{
    WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
    builder.Logging.SetMinimumLevel(LogLevel.Error);
    builder.WebHost.UseUrls($"http://127.0.0.1:{http}");
    return builder;
}

static void MapStats(WebApplication app)
{
    app.MapGet("/health", () => "ok");
    app.MapGet("/stats", () =>
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return new { heapBytes = GC.GetTotalMemory(forceFullCollection: true), workingSetBytes = Environment.WorkingSet };
    });

    // Apart from /stats, which collects: reading the counters must not add collections to what they count.
    app.MapGet("/counters", ProcessCounters.Current);
}

static async Task<int> RunSilo(int http, int siloPort, int gatewayPort, bool countGrainCalls)
{
    WebApplicationBuilder builder = NewBuilder(http);
    GrainCallCounter counter = new();
    builder.UseOrleans(silo =>
    {
        silo.UseLocalhostClustering(siloPort, gatewayPort, null, "gw-bench", "gw-bench");
        silo.AddMemoryGrainStorage("bench");
        silo.AddGrainWire(gw =>
        {
            gw.ConfigureRoom("bench", room => room.StorageProvider = "bench");
            gw.ConfigureRoom("bench-kept", room => room.StorageProvider = "bench");
        });
        if (countGrainCalls)
        {
            silo.AddIncomingGrainCallFilter(counter);
        }
    });
    WebApplication app = builder.Build();
    MapStats(app);
    if (countGrainCalls)
    {
        app.MapGet("/grain-calls", counter.Read);
    }

    await app.RunAsync();
    return 0;
}

static async Task<int> RunGateway(int http, int orleansGatewayPort, bool withClaims, int maxOutgoingQueue, int maxOutgoingBytes, bool dashboard)
{
    if (dashboard && !LoadOptions.DashboardBuilt)
    {
        return Fail("This build of the benchmark has no dashboard.");
    }

    WebApplicationBuilder builder = NewBuilder(http);
    builder.UseOrleansClient(client =>
    {
        client.UseLocalhostClustering(orleansGatewayPort, "gw-bench", "gw-bench");
        client.AddGrainWireClient();
    });
    if (withClaims)
    {
        // Before AddGrainWireGateway, which only adds the development authenticator if none is registered.
        builder.Services.AddSingleton<IConnectionAuthenticator, BenchAuthenticator>();
    }

    builder.Services.AddGrainWireGateway(options =>
    {
        options.RoomCreationsPerMinute = int.MaxValue;
        if (maxOutgoingQueue > 0)
        {
            options.MaxOutgoingQueue = maxOutgoingQueue;
        }

        if (maxOutgoingBytes > 0)
        {
            // By name: this benchmark is also built against the last gateway on MQTTnet, which has no such option.
            PropertyInfo limit = typeof(GrainWireGatewayOptions).GetProperty("MaxOutgoingBytes")
                ?? throw new InvalidOperationException("This gateway has no MaxOutgoingBytes option.");
            limit.SetValue(options, maxOutgoingBytes);
        }
    });
    if (dashboard)
    {
        AddDashboard(builder);
    }

    WebApplication app = builder.Build();
    app.MapGrainWire();
    if (dashboard)
    {
        MapDashboard(app);
    }

    MapStats(app);
    await app.RunAsync();
    return 0;
}

// The dashboard's calls are in methods of their own that are never inlined, so that a gateway nobody looks at compiles
// and runs no code of the dashboard. Its assembly is loaded in every process all the same, the silo's too: Orleans' code
// generator lists GrainWire.Dashboard, which has Orleans-generated code of its own, as an application part of this
// assembly, and Orleans loads every part when it starts. Only a build without the dashboard has no such load.

/// <summary>Adds the dashboard, open without authorization, as a host outside Development would set it.</summary>
/// <exception cref="InvalidOperationException">This build has no dashboard; <c>LoadOptions.Problem()</c> refuses --look before.</exception>
[MethodImpl(MethodImplOptions.NoInlining)]
static void AddDashboard(WebApplicationBuilder builder)
{
#if DASHBOARD
    // The gateways run in Development, where the dashboard is open anyway.
    builder.Services.AddGrainWireDashboard(options => options.AllowAnonymousAccess = true);
#else
    throw new InvalidOperationException("This build of the benchmark has no dashboard.");
#endif
}

/// <summary>Maps the dashboard at /grainwire.</summary>
/// <exception cref="InvalidOperationException">This build has no dashboard.</exception>
[MethodImpl(MethodImplOptions.NoInlining)]
static void MapDashboard(WebApplication app)
{
#if DASHBOARD
    app.MapGrainWireDashboard();
#else
    throw new InvalidOperationException("This build of the benchmark has no dashboard.");
#endif
}

// ---------------------------------------------------------------- the benchmark

static async Task<int> RunBenchmark(LoadOptions options, string? outFile)
{
    if (options.Problem() is string problem)
    {
        return Fail(problem);
    }

    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    StringBuilder report = new();
    void Line(string text = "")
    {
        Console.WriteLine(text);
        report.AppendLine(text);
    }

    Line(Machine());
    Line($"Code: {Code()}.");
    Line("Topology: 1 Orleans silo + 2 standalone gateways + the load generator, all on this machine. Rooms are persistent (Orleans in-memory storage).");
    if (options.InboxQos > 0 || options.GatewayArguments.Length > 0)
    {
        Line($"Not the defaults: inbox at QoS {options.InboxQos}{(options.GatewayArguments.Length > 0 ? $"; gateways started with{options.GatewayArguments}" : "")}.");
    }

    if (options.Look)
    {
        Line($"Someone looks at the rooms: the first gateway maps the dashboard, which is asked for the list of rooms and for one room, each {LoadOptions.LookPeriodMs / 1000} s after its last answer, while the commands run.");
    }

    if (options.Failing)
    {
        Line($"Failing rooms: every room's first player also sends \"fail\", which throws, every {LoadOptions.FailPeriodMs / 1000} s while the commands run; not in the latencies.");
    }

    Line();
    List<IReadOnlyList<Figure>> small = [];
    List<IReadOnlyList<Figure>> big = [];
    List<IReadOnlyList<Figure>> dumps = [];
    int exitCode = 0;
    try
    {
        for (int run = 1; run <= options.Runs; run++)
        {
            if (options.Runs > 1)
            {
                Line($"# Run {run} of {options.Runs}");
                Line();
            }

            await LoadRun(options, run, small, big, dumps, Line);
        }
    }
    catch (Exception e)
    {
        // What the earlier runs measured is still written.
        Line($"The benchmark stopped: {e.Message}");
        exitCode = 1;
    }

    if (options.Runs > 1)
    {
        Summary("Many small rooms", small);
        Summary("Big room", big);
        Summary("Silo heap dump", dumps);
    }

    if (outFile is not null)
    {
        await File.WriteAllTextAsync(outFile, report.ToString());
    }

    return exitCode;

    void Summary(string workload, List<IReadOnlyList<Figure>> runs)
    {
        if (runs.Count == 0)
        {
            return;
        }

        Line($"# {workload}: {runs.Count} runs and their medians");
        Line();
        foreach (string row in FigureTable.Render(runs))
        {
            Line(row);
        }

        Line();
    }
}

/// <summary>
/// One run of the workloads that were asked for, in fresh processes: one silo and two gateways. With --gcdump, the
/// silo's heap is dumped after the last workload; a dump that fails is reported and does not stop the run.
/// </summary>
static async Task LoadRun(LoadOptions options, int run, List<IReadOnlyList<Figure>> small, List<IReadOnlyList<Figure>> big,
    List<IReadOnlyList<Figure>> dumps, Action<string> line)
{
    await PortBudget.WaitForAsync(options.Connections, line);   // before the servers take their ports
    int siloHttp = FreePort();
    int orleansGateway = FreePort();
    int[] gatewayHttp = [FreePort(), FreePort()];
    List<Process> processes =
    [
        Spawn($"silo --http {siloHttp} --silo-port {FreePort()} --gateway-port {orleansGateway}"),
    ];
    try
    {
        await WaitForHealth(siloHttp);
        processes.Add(Spawn($"gateway --http {gatewayHttp[0]} --gateway-port {orleansGateway}{options.FirstGatewayArguments}"));
        processes.Add(Spawn($"gateway --http {gatewayHttp[1]} --gateway-port {orleansGateway}{options.GatewayArguments}"));
        await Task.WhenAll(WaitForHealth(gatewayHttp[0]), WaitForHealth(gatewayHttp[1]));
        string[] urls = [.. gatewayHttp.Select(p => $"ws://127.0.0.1:{p}/mqtt")];
        int[] stats = [siloHttp, gatewayHttp[0], gatewayHttp[1]];
        string dashboard = $"http://127.0.0.1:{gatewayHttp[0]}/grainwire/";

        if (options.SmallRooms)
        {
            small.Add(await ManySmallRooms(options, urls, stats, await Heaps(stats), dashboard, line));
            await Task.Delay(3000);
        }

        if (options.BigRoom)
        {
            big.Add(await BigRoom(options, urls, stats, await Heaps(stats), processes[2], dashboard, line));
        }

        if (options.GcDump is not null)
        {
            bool gcAdaptationOff = Environment.GetEnvironmentVariable("DOTNET_GCDynamicAdaptationMode") == "0";
            string dump = Path.Combine(options.GcDump, options.SiloDumpName(run, gcAdaptationOff));
            (HeapDump? heapDump, string? unreadable) = await DumpHeap(processes[0].Id, dump, "the silo", line) is string failure
                ? (null, failure)
                : ReadDump(dump);
            if (heapDump is null)
            {
                line($"- No heap dump of the silo: {unreadable}.");
            }
            else
            {
                long heap = heapDump.TotalBytes;
                TypeCount problems = HeapAttribution.CountOf(heapDump.Types, "GrainWire.Internal.RoomProblem");
                line($"- The silo's heap in the dump: {heap:N0} bytes. Problems kept (GrainWire.Internal.RoomProblem): {problems.Objects:N0}, {problems.Bytes:N0} bytes of their own, without their strings");
                List<Figure> figures =
                [
                    new Figure("Silo heap in the dump (MB)", heap / 1024.0 / 1024.0),
                    new Figure("Problems kept", problems.Objects, "N0"),
                    new Figure("Problems' own bytes, without their strings", problems.Bytes, "N0"),
                ];
                if (HeapAttribution.ProblemShape() is (int stringFields, int maxCharacters))
                {
                    long bound = HeapAttribution.UpperBound(problems, stringFields, maxCharacters);
                    line($"- Upper bound of the problems' bytes, strings included: {bound:N0} bytes ({Mb(bound)} MB): their own bytes, and for each problem {maxCharacters:N0} characters at 2 bytes and {HeapAttribution.StringOverhead} bytes of header for each of its {stringFields} string fields. Not a measurement: shared, null and shorter strings make the true figure smaller");
                    figures.Add(new Figure("Problems' bytes, upper bound", bound, "N0"));
                }

                line("");
                dumps.Add(figures);
            }
        }
    }
    finally
    {
        Kill(processes);
    }
}

/// <summary>Workload 2 of the design: many rooms of two players, one command every 5 seconds per room, or more often by the rate.</summary>
static async Task<IReadOnlyList<Figure>> ManySmallRooms(LoadOptions options, string[] urls, int[] stats, long[] baseline, string dashboard, Action<string> line)
{
    int rooms = options.Rooms;
    int seconds = options.Seconds;
    int period = options.PeriodMs;
    line($"## Many small rooms: {rooms:N0} rooms x 2 players, 1 command per room every {period / 1000.0:0.###} s, for {seconds} s");
    List<Figure> figures = [];
    Stats delivery = new();
    BenchClient[] clients = new BenchClient[rooms * 2];
    string run = Guid.NewGuid().ToString("N")[..8];
    Stopwatch setup = Stopwatch.StartNew();
    await Parallel.ForAsync(0, rooms, new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (i, _) =>
    {
        // The two players of a room sit on different gateways.
        BenchClient first = clients[i * 2] = new BenchClient($"s{run}-{i}-a", delivery, options.InboxQos);
        BenchClient second = clients[(i * 2) + 1] = new BenchClient($"s{run}-{i}-b", delivery, options.InboxQos);
        await first.ConnectAsync(urls[0]);
        await second.ConnectAsync(urls[1]);
        await first.JoinAsync($"bench/s{run}-{i}", create: true, snapshotBytes: 256);
        await second.JoinAsync($"bench/s{run}-{i}", create: false, snapshotBytes: 0);
    });
    line($"- Setup: {rooms * 2:N0} connections and {rooms:N0} rooms in {setup.Elapsed.TotalSeconds:F1} s");
    figures.Add(new Figure("Setup (s)", setup.Elapsed.TotalSeconds));

    long[] after = await Heaps(stats);
    double siloPerRoom = (after[0] - baseline[0]) / 1024.0 / rooms;
    double gatewaysPerConnection = (after[1] + after[2] - baseline[1] - baseline[2]) / 1024.0 / (rooms * 2);
    line($"- Memory: silo {siloPerRoom:F1} KB per room; gateways {gatewaysPerConnection:F1} KB per connection (managed heap after a full GC)");

    Stats requests = new();
    int failed = 0;
    int[] accepted = new int[rooms];   // one task sends all the commands of a room, so no two threads count for it
    string pad = new('p', 64);
    int dropped = BenchClient.Dropped;
    ProcessCounters[] before = await Counters(stats);
    Stopwatch stop = Stopwatch.StartNew();
    using CancellationTokenSource window = new();
    DashboardLook? look = options.Look ? new DashboardLook(dashboard, "bench", $"s{run}-0") : null;
    FailingCommands? failing = options.Failing ? new FailingCommands() : null;
    Task looking = look?.RunAsync(TimeSpan.FromMilliseconds(LoadOptions.LookPeriodMs), window.Token) ?? Task.CompletedTask;
    Task failures = failing?.RunAsync([.. Enumerable.Range(0, rooms).Select<int, Func<Task<bool?>>>(i => () => clients[i * 2].FailAsync($"bench/s{run}-{i}"))],
        TimeSpan.FromMilliseconds(LoadOptions.FailPeriodMs), window.Token) ?? Task.CompletedTask;
    List<Task> tasks = [];
    for (int i = 0; i < rooms; i++)
    {
        int room = i;
        tasks.Add(Task.Run(async () =>
        {
            await Task.Delay(Random.Shared.Next(period)); // spread the rooms over the period
            int turn = 0;
            while (stop.Elapsed.TotalSeconds < seconds)
            {
                long started = Stopwatch.GetTimestamp();
                bool ok = await clients[(room * 2) + (turn++ % 2)].SayAsync($"bench/s{run}-{room}", pad);
                if (ok)
                {
                    requests.Record(Stopwatch.GetElapsedTime(started));
                    accepted[room]++;
                }
                else
                {
                    Interlocked.Increment(ref failed);
                }

                if (stop.Elapsed.TotalMilliseconds + period >= seconds * 1000.0)
                {
                    break;   // the next command would come after the end: nothing to wait for
                }

                await Task.Delay(period);
            }
        }));
    }

    // The counters are read when the declared time is over, so that they cover the same span at every rate. What the
    // processes do after that, until the last reply and the last delivery are in, is reported apart.
    TimeSpan left = TimeSpan.FromSeconds(seconds) - stop.Elapsed;
    if (left > TimeSpan.Zero)
    {
        await Task.Delay(left);
    }

    window.Cancel();
    ProcessCounters[] atEnd = await Counters(stats);
    double windowSeconds = stop.Elapsed.TotalSeconds;
    await Task.WhenAll([.. tasks, looking, failures]);
    await Task.Delay(1000);
    ProcessCounters[] afterwards = await Counters(stats);
    double tail = stop.Elapsed.TotalSeconds - windowSeconds;
    ProcessCounters[] used = Used(before, atEnd);
    ProcessCounters[] drain = Used(atEnd, afterwards);
    dropped = BenchClient.Dropped - dropped;
    (double P50, double P95, double P99, double Max) r = requests.Percentiles();
    (double P50, double P95, double P99, double Max) d = delivery.Percentiles();

    // Every command that was answered makes one event for each of the two players of its room. Each player is compared
    // with what its own room should have sent it.
    DeliveryTally deliveries = DeliveryTally.Of(clients.Select((client, i) => ((long)accepted[i / 2], client.SaidDistinct, client.SaidDuplicates)));
    line($"- Commands: {requests.Count:N0} completed ({requests.Count / (double)seconds:F0}/s), {failed} failed");
    line($"- Request to reply: p50 {r.P50:F1} ms, p95 {r.P95:F1} ms, p99 {r.P99:F1} ms, max {r.Max:F0} ms");
    line($"- Command to event at both players: p50 {d.P50:F1} ms, p95 {d.P95:F1} ms, p99 {d.P99:F1} ms, max {d.Max:F0} ms; {deliveries}");
    line($"- Gateways, while the commands ran ({windowSeconds:F1} s): {Describe(used[1] + used[2])}");
    line($"- Silo, while the commands ran ({windowSeconds:F1} s): {Describe(used[0])}");
    line($"- Afterwards, until a second after the last reply ({tail:F1} s): gateways {Describe(drain[1] + drain[2])}; silo {Describe(drain[0])}");
    line($"- Connections that ended while the commands ran: {dropped:N0}");
    LookAndFailLines(look, failing, line);
    line("");

    figures.Add(new Figure("Commands completed", requests.Count, "N0"));
    figures.Add(new Figure("Commands per second", requests.Count / (double)seconds, "F0"));
    figures.Add(new Figure("Commands failed", failed, "N0"));
    figures.Add(new Figure("Deliveries missing", deliveries.Missing, "N0"));
    figures.Add(new Figure("Deliveries duplicated", deliveries.Duplicates, "N0"));
    figures.Add(new Figure("Deliveries not expected", deliveries.Unexpected, "N0"));
    figures.Add(new Figure("Connections ended", dropped, "N0"));
    AddLatency(figures, "Request to reply", r);
    AddLatency(figures, "Command to event", d);
    AddCounters(figures, "Gateways", used[1] + used[2]);
    AddCounters(figures, "Silo", used[0]);
    figures.Add(new Figure("Counters read after (s)", windowSeconds));
    figures.Add(new Figure("Gateways, afterwards: CPU (s)", (drain[1] + drain[2]).CpuMs / 1000));
    figures.Add(new Figure("Silo, afterwards: CPU (s)", drain[0].CpuMs / 1000));
    figures.Add(new Figure("Afterwards (s)", tail));
    figures.Add(new Figure("Silo memory per room (KB)", siloPerRoom));
    figures.Add(new Figure("Gateway memory per connection (KB)", gatewaysPerConnection));
    AddLookAndFail(figures, look, failing);

    await Parallel.ForEachAsync(clients, new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (client, _) => await client.DisposeAsync());
    return figures;
}

/// <summary>Workload 1 of the design: one room of 1,000 members on two gateways, 5 events/s, 512-byte events, 50 KB snapshots; then a gateway is killed.</summary>
static async Task<IReadOnlyList<Figure>> BigRoom(LoadOptions options, string[] urls, int[] stats, long[] baseline, Process secondGateway, string dashboard,
    Action<string> line)
{
    int members = options.Members;
    int seconds = options.Seconds;
    List<Figure> figures = [];
    line($"## Big room: {members:N0} members on 2 gateways, 5 events/s, 512-byte events, 50 KB snapshots, for {seconds} s");
    Stats delivery = new();
    string room = $"bench/big-{Guid.NewGuid().ToString("N")[..8]}";
    BenchClient[] clients = new BenchClient[members];
    int dropped = BenchClient.Dropped;
    long presenceBefore = BenchClient.PresenceReceived;
    int joinedSoFar = 0;
    ProcessCounters[] before = await Counters(stats);
    Stopwatch setup = Stopwatch.StartNew();
    clients[0] = new BenchClient("big-0", delivery, options.InboxQos);
    await clients[0].ConnectAsync(urls[0]);
    await clients[0].JoinAsync(room, create: true, snapshotBytes: 50_000);
    long firstSnapshot = clients[0].SnapshotBytes;
    joinedSoFar = 1;
    try
    {
        await Parallel.ForAsync(1, members, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
        {
            clients[i] = new BenchClient($"big-{i}", delivery, options.InboxQos);
            await clients[i].ConnectAsync(urls[i % 2]);
            await clients[i].JoinAsync(room, create: false, snapshotBytes: 0);
            Interlocked.Increment(ref joinedSoFar);
        });
    }
    catch (Exception e)
    {
        // A snapshot carries the roster, so it grows with every member. Say how far the room got and how large it was.
        long largestSoFar = clients.Max(client => client is null ? 0 : client.SnapshotBytes);
        throw new InvalidOperationException(
            $"the room stopped filling at {Volatile.Read(ref joinedSoFar):N0} of {members:N0} members. The snapshot was {firstSnapshot:N0} bytes on the wire for the first member and {largestSoFar:N0} bytes for the largest that arrived. {e.Message}", e);
    }

    TimeSpan joined = setup.Elapsed;
    ProcessCounters[] atJoined = await Counters(stats);

    // Every join tells every member that was there before it, so the joins make n(n-1)/2 "$presence" events in all,
    // whatever their order. They are counted: a quiet inbox does not show that they arrived. One that the room sends
    // between a member's join and the moment the gateway attaches that member is not delivered to it; a real client
    // sees the gap in its sequence numbers and syncs, and this one counts it as missing.
    long presenceExpected = (long)members * (members - 1) / 2;
    Stopwatch sinceJoined = Stopwatch.StartNew();
    PresenceWait presence = await BenchClient.WaitForPresenceAsync(presenceBefore, presenceExpected, quiet: TimeSpan.FromSeconds(3), limit: TimeSpan.FromMinutes(2));
    ProcessCounters[] atPresence = await Counters(stats);
    double presenceTail = sinceJoined.Elapsed.TotalSeconds;
    ProcessCounters[] joining = Used(before, atJoined);
    ProcessCounters[] catchingUp = Used(atJoined, atPresence);
    long largestSnapshot = clients.Max(client => client.SnapshotBytes);
    line($"- Setup: {members:N0} members joined in {joined.TotalSeconds:F1} s. A snapshot carries the room's 50 KB and its roster: {firstSnapshot:N0} bytes on the wire for the first member, {largestSnapshot:N0} bytes for the largest");
    line($"- Presence: every join tells every earlier member, {presenceExpected:N0} messages in all; {presence}");
    line($"- Gateways, while the members joined ({joined.TotalSeconds:F1} s): {Describe(joining[1] + joining[2])}");
    line($"- Silo, while the members joined ({joined.TotalSeconds:F1} s): {Describe(joining[0])}");
    line($"- Afterwards, until the wait for the presence messages ended ({presenceTail:F1} s): gateways {Describe(catchingUp[1] + catchingUp[2])}; silo {Describe(catchingUp[0])}");

    long[] after = await Heaps(stats);
    double siloMb = (after[0] - baseline[0]) / 1024.0 / 1024.0;
    double gatewaysPerConnection = (after[1] + after[2] - baseline[1] - baseline[2]) / 1024.0 / members;
    line($"- Memory: silo {siloMb:F1} MB for the room; gateways {gatewaysPerConnection:F1} KB per connection");

    Stats requests = new();
    string pad = new('p', 440);   // makes the event about 512 bytes on the wire
    ProcessCounters[] beforeEvents = await Counters(stats);
    Stopwatch stop = Stopwatch.StartNew();
    using CancellationTokenSource window = new();
    DashboardLook? look = options.Look ? new DashboardLook(dashboard, "bench", room["bench/".Length..]) : null;
    FailingCommands? failing = options.Failing ? new FailingCommands() : null;
    Task looking = look?.RunAsync(TimeSpan.FromMilliseconds(LoadOptions.LookPeriodMs), window.Token) ?? Task.CompletedTask;
    Task failures = failing?.RunAsync([() => clients[0].FailAsync(room)], TimeSpan.FromMilliseconds(LoadOptions.FailPeriodMs), window.Token) ?? Task.CompletedTask;
    int sent = 0;
    List<Task<bool>> answers = [];
    while (stop.Elapsed.TotalSeconds < seconds)
    {
        BenchClient sender = clients[sent++ % members];
        long started = Stopwatch.GetTimestamp();
        answers.Add(sender.SayAsync(room, pad).ContinueWith(t =>
        {
            bool answered = t.IsCompletedSuccessfully && t.Result;
            if (answered)
            {
                requests.Record(Stopwatch.GetElapsedTime(started));
            }

            return answered;
        }, TaskScheduler.Default));
        await Task.Delay(200);
    }

    // The counters are read when the declared time is over; what follows is reported apart.
    window.Cancel();
    ProcessCounters[] atEnd = await Counters(stats);
    double windowSeconds = stop.Elapsed.TotalSeconds;

    // Every command is waited for, for a bounded time. One that is still without a reply then has failed: it would
    // otherwise be in neither the failures nor the latencies. A failing command being sent has 60 s of its own.
    await Task.WhenAny(Task.WhenAll(answers), Task.Delay(TimeSpan.FromSeconds(10)));
    await Task.WhenAll(looking, failures);
    int accepted = answers.Count(answer => answer.IsCompletedSuccessfully && answer.Result);
    int failed = sent - accepted;
    await Task.Delay(2000);
    ProcessCounters[] afterwards = await Counters(stats);
    double tail = stop.Elapsed.TotalSeconds - windowSeconds;
    ProcessCounters[] used = Used(beforeEvents, atEnd);
    ProcessCounters[] drain = Used(atEnd, afterwards);
    dropped = BenchClient.Dropped - dropped;   // read before the gateway is killed, which ends half of them on purpose
    long presenceLate = BenchClient.PresenceReceived - presenceBefore - presence.Arrived;
    (double P50, double P95, double P99, double Max) r = requests.Percentiles();
    (double P50, double P95, double P99, double Max) d = delivery.Percentiles();

    // Only a command the room accepted makes an event, and it makes one for every member. Each member is compared
    // with that number: a copy at one member does not stand in for an event another member never had.
    DeliveryTally deliveries = DeliveryTally.Of(clients.Select(client => ((long)accepted, client.SaidDistinct, client.SaidDuplicates)));
    line($"- Events: {sent:N0} commands ({failed} failed); {deliveries}");
    line($"- Request to reply: p50 {r.P50:F1} ms, p95 {r.P95:F1} ms, p99 {r.P99:F1} ms, max {r.Max:F0} ms");
    line($"- Command to event at every member: p50 {d.P50:F1} ms, p95 {d.P95:F1} ms, p99 {d.P99:F1} ms, max {d.Max:F0} ms");
    line($"- Gateways, while the events ran ({windowSeconds:F1} s): {Describe(used[1] + used[2])}");
    line($"- Silo, while the events ran ({windowSeconds:F1} s): {Describe(used[0])}");
    line($"- Afterwards, until the replies and deliveries were in ({tail:F1} s): gateways {Describe(drain[1] + drain[2])}; silo {Describe(drain[0])}");
    if (presenceLate != 0)
    {
        line($"- Presence messages that arrived after they were counted, where none is expected: {presenceLate:N0}");
    }

    line($"- Connections that ended before the gateway was killed: {dropped:N0}");
    LookAndFailLines(look, failing, line);

    figures.Add(new Figure("Members joined (s)", joined.TotalSeconds));
    figures.Add(new Figure("Last presence message, after the last join (s)", presence.LastArrival.TotalSeconds));
    figures.Add(new Figure("Presence messages missing", presence.Missing, "N0"));
    figures.Add(new Figure("First snapshot (bytes)", firstSnapshot, "N0"));
    figures.Add(new Figure("Largest snapshot (bytes)", largestSnapshot, "N0"));
    figures.Add(new Figure("Commands sent", sent, "N0"));
    figures.Add(new Figure("Commands failed", failed, "N0"));
    figures.Add(new Figure("Deliveries missing", deliveries.Missing, "N0"));
    figures.Add(new Figure("Deliveries duplicated", deliveries.Duplicates, "N0"));
    figures.Add(new Figure("Deliveries not expected", deliveries.Unexpected, "N0"));
    figures.Add(new Figure("Connections ended", dropped, "N0"));
    AddLatency(figures, "Request to reply", r);
    AddLatency(figures, "Command to event", d);
    AddCounters(figures, "Gateways, events", used[1] + used[2]);
    AddCounters(figures, "Silo, events", used[0]);
    figures.Add(new Figure("Events: counters read after (s)", windowSeconds));
    figures.Add(new Figure("Gateways, after the events: CPU (s)", (drain[1] + drain[2]).CpuMs / 1000));
    figures.Add(new Figure("Silo, after the events: CPU (s)", drain[0].CpuMs / 1000));
    AddCounters(figures, "Gateways, joining", joining[1] + joining[2]);
    AddCounters(figures, "Silo, joining", joining[0]);
    figures.Add(new Figure("Gateways, after the joins: CPU (s)", (catchingUp[1] + catchingUp[2]).CpuMs / 1000));
    figures.Add(new Figure("Silo, after the joins: CPU (s)", catchingUp[0].CpuMs / 1000));
    figures.Add(new Figure("Silo memory for the room (MB)", siloMb));
    figures.Add(new Figure("Gateway memory per connection (KB)", gatewaysPerConnection));
    AddLookAndFail(figures, look, failing);

    // Kill the second gateway outright. Its members reconnect to the first one and join again.
    BenchClient[] orphans = [.. Enumerable.Range(0, members).Where(i => i % 2 == 1).Select(i => clients[i])];
    int recovered = 0;
    TaskCompletionSource allBack = new(TaskCreationOptions.RunContinuationsAsynchronously);
    foreach (BenchClient? client in orphans)
    {
        int once = 0;
        client.Disconnected = async () =>
        {
            if (Interlocked.Exchange(ref once, 1) == 1)
            {
                return;
            }

            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    await client.ConnectAsync(urls[0]);
                    await client.JoinAsync(room, create: false, snapshotBytes: 0);
                    break;
                }
                catch when (attempt < 20)
                {
                    await Task.Delay(250);
                }
            }

            if (Interlocked.Increment(ref recovered) == orphans.Length)
            {
                allBack.TrySetResult();
            }
        };
    }

    Stopwatch resync = Stopwatch.StartNew();
    secondGateway.Kill(entireProcessTree: true);
    bool finished = await Task.WhenAny(allBack.Task, Task.Delay(TimeSpan.FromSeconds(120))) == allBack.Task;
    line(finished
        ? $"- Gateway killed: all {orphans.Length:N0} of its members were back on the other gateway with a fresh snapshot after {resync.Elapsed.TotalSeconds:F1} s"
        : $"- Gateway killed: only {recovered:N0} of {orphans.Length:N0} members were back after 120 s");
    figures.Add(new Figure("Members back after the kill", recovered, "N0"));
    figures.Add(new Figure("Back after the kill (s)", resync.Elapsed.TotalSeconds));

    // The room still works for everyone.
    long[] had = [.. clients.Select(client => client.SaidDistinct)];
    await clients[0].SayAsync(room, pad);
    await Task.Delay(2000);
    int reached = clients.Where((client, i) => client.SaidDistinct > had[i]).Count();   // members, not messages: a copy is not a second member
    line($"- After recovery one more event reached {reached:N0} of {members:N0} members");
    line("");
    figures.Add(new Figure("Members the event after recovery reached", reached, "N0"));

    await Parallel.ForEachAsync(clients, new ParallelOptions { MaxDegreeOfParallelism = 64 }, async (client, _) => await client.DisposeAsync());
    return figures;
}

// ---------------------------------------------------------------- drops (what a dropped connection costs)

static async Task<int> RunDrops(DropsOptions options)
{
    if (options.Problem() is string problem)
    {
        return Fail(problem);
    }

    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    StringBuilder report = new();
    void Line(string text = "")
    {
        Console.WriteLine(text);
        report.AppendLine(text);
    }

    Line(Machine());
    Line($"Code: {Code()}.");
    Line("Topology: 1 Orleans silo + 2 standalone gateways + the load generator, all on this machine. Rooms keep their events (bench-kept), in Orleans in-memory storage.");
    Line($"Setting: {options.Players:N0} players, rooms of {options.Members}, {options.RoomsPerPlayer} room(s) per player, a command per room every {options.PeriodMs} ms, "
        + $"{options.Drops:N0} drops of {options.DropSeconds} s between {options.WindowStart.TotalSeconds:F0} s and {options.WindowEnd.TotalSeconds:F0} s of {options.Seconds} s, inbox at QoS 0.");
    Line($"Collector: {(options.GcAdaptationOff ? "DOTNET_GCDynamicAdaptationMode=0 (for bytes allocated)" : "the default (for CPU and latencies)")}.");
    Line();

    List<IReadOnlyList<Figure>> pairs = [];
    List<PairReading> controls = [];
    List<double> drops = [];
    int exitCode = 0;
    try
    {
        for (int run = 1; run <= options.Runs; run++)
        {
            Line($"# Pair {run} of {options.Runs}");
            Line();
            IReadOnlyList<PlannedDrop> schedule = DropSchedule.Plan(options.Players, options.Drops, options.WindowStart, options.WindowEnd, seed: run);
            DropsRunResult withDrops = await DropsRun(options, withDrops: true, schedule, Line);
            await Task.Delay(3000);
            DropsRunResult control = await DropsRun(options, withDrops: false, schedule, Line);
            List<Figure> figures = [.. DropCost.PerDrop(withDrops.Reading, control.Reading, options.RoomsPerPlayer)];
            figures.AddRange(withDrops.Figures);
            figures.AddRange(control.Figures.Select(figure => figure with { Name = $"Control: {figure.Name}" }));
            pairs.Add(figures);
            controls.Add(control.Reading);
            drops.Add(withDrops.Reading.Drops);
        }
    }
    catch (Exception e)
    {
        // What the earlier pairs measured is still written.
        Line($"The benchmark stopped: {e.Message}");
        exitCode = 1;
    }

    if (pairs.Count > 0)
    {
        Line($"# {pairs.Count} pairs and their medians");
        Line();
        foreach (string row in FigureTable.Render(pairs))
        {
            Line(row);
        }

        Line();
        if (pairs.Count > 1 && FigureTable.Median(drops) > 0)
        {
            // A per-drop figure smaller than how much the controls differ from each other is not a cost but noise.
            double medianDrops = FigureTable.Median(drops);
            Noise("Silo CPU per drop (ms)", "ms", [.. controls.Select(reading => reading.Silo.CpuMs)]);
            Noise("Gateways CPU per drop (ms)", "ms", [.. controls.Select(reading => reading.Gateways.CpuMs)]);
            Noise("Silo KB allocated per drop", "KB", [.. controls.Select(reading => reading.Silo.AllocatedBytes / 1024.0)]);
            Noise("Gateways KB allocated per drop", "KB", [.. controls.Select(reading => reading.Gateways.AllocatedBytes / 1024.0)]);
            if (!options.GcAdaptationOff)
            {
                Line("Bytes allocated are compared only between runs with --gc-adaptation-off (AGENTS.md); these runs had the default collector.");
            }

            Line();

            void Noise(string figure, string unit, double[] controlValues)
            {
                double perDrop = FigureTable.Median([.. pairs.Select(figures => figures.Single(f => f.Name == figure).Value)]);
                Line($"- {figure}: median {perDrop:F2} {unit}; the controls' spread divided by the drops: {DropCost.NoisePerDrop(controlValues, medianDrops):F2} {unit}.");
            }
        }
    }

    if (options.Out is not null)
    {
        await File.WriteAllTextAsync(options.Out, report.ToString());
    }

    return exitCode;
}

/// <summary>One run of a pair in fresh processes: a silo that counts room calls and two gateways.</summary>
static async Task<DropsRunResult> DropsRun(DropsOptions options, bool withDrops, IReadOnlyList<PlannedDrop> schedule, Action<string> line)
{
    await PortBudget.WaitForAsync(options.Connections, line);
    int siloHttp = FreePort();
    int orleansGateway = FreePort();
    int[] gatewayHttp = [FreePort(), FreePort()];
    List<Process> processes = [Spawn($"silo --http {siloHttp} --silo-port {FreePort()} --gateway-port {orleansGateway} --count-grain-calls", options.GcAdaptationOff)];
    try
    {
        await WaitForHealth(siloHttp);
        processes.Add(Spawn($"gateway --http {gatewayHttp[0]} --gateway-port {orleansGateway}", options.GcAdaptationOff));
        processes.Add(Spawn($"gateway --http {gatewayHttp[1]} --gateway-port {orleansGateway}", options.GcAdaptationOff));
        await Task.WhenAll(WaitForHealth(gatewayHttp[0]), WaitForHealth(gatewayHttp[1]));
        string[] urls = [.. gatewayHttp.Select(p => $"ws://127.0.0.1:{p}/mqtt")];
        return await DropsWorkload.RunAsync(options, urls, siloHttp, gatewayHttp, withDrops, schedule, line);
    }
    finally
    {
        Kill(processes);
    }
}

// ---------------------------------------------------------------- idle connections (step 0)

static async Task<int> RunIdle(int connections, int factor, int roomsPerConnection, int inboxQos, int churnWait, string? outFile, string? gcdump, int gcdumpState)
{
    if (inboxQos is < 0 or > 2)
    {
        return Fail("--inbox-qos must be 0, 1 or 2.");
    }

    if (gcdumpState is < 2 or > 4)
    {
        return Fail("--gcdump-state must be 2, 3 or 4.");
    }

    if (churnWait is < 0 or > 3600)
    {
        return Fail("--churn-wait must be between 0 and 3600 seconds.");
    }

    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    StringBuilder report = new();
    void Line(string text = "")
    {
        Console.WriteLine(text);
        report.AppendLine(text);
    }

    Line(Machine());
    Line($"Code: {Code()}.");
    IdleStates small, large;
    List<string> dumpFailures = [];
    try
    {
        small = await IdleRun(connections, roomsPerConnection, inboxQos, churnWait, gcdump, gcdumpState, dumpFailures, Line);
        large = await IdleRun(connections * factor, roomsPerConnection, inboxQos, churnWait, gcdump, gcdumpState, dumpFailures, Line);
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"The idle run stopped: {e.Message}");
        return 1;
    }

    Fit Heap(Func<IdleStates, HeapSample> state) => Slope.Between(small.Connections, state(small).HeapBytes, large.Connections, state(large).HeapBytes);
    Fit WorkingSet(Func<IdleStates, HeapSample> state) => Slope.Between(small.Connections, state(small).WorkingSetBytes, large.Connections, state(large).WorkingSetBytes);
    void Row(string name, Func<IdleStates, HeapSample> state) =>
        Line($"| {name} | {Heap(state).PerConnection:N0} | {Mb(Heap(state).Fixed)} | {WorkingSet(state).PerConnection:N0} |");

    int RoomsOf(IdleStates states) => states.Connections / 2 * roomsPerConnection;
    Fit silo = Slope.Between(RoomsOf(small), small.SiloJoined.HeapBytes, RoomsOf(large), large.SiloJoined.HeapBytes);

    Line();
    Line($"Idle connections on the gateway ({Transport()}): {small.Connections:N0} and {large.Connections:N0} connections, {roomsPerConnection} room(s) of two per pair, three claims each, inbox at QoS {inboxQos}.");
    Line("Per connection is the slope between the two counts. \"Fixed\" is the line's value at no connections.");
    Line();
    Line("| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |");
    Line("|---|---|---|---|");
    Row("1. Connected and subscribed", s => s.Connected);
    Row("2. Joined", s => s.Joined);
    Row("3. Active, then idle", s => s.ActiveThenIdle);
    Row("2 again, after churn", s => s.JoinedAgain);
    Line();
    Line($"- Kept after activity, per connection (state 3 − state 2): {Heap(s => s.ActiveThenIdle).PerConnection - Heap(s => s.Joined).PerConnection:N0} bytes");
    Line($"- Kept after activity, in all: {Mb(small.ActiveThenIdle.HeapBytes - small.Joined.HeapBytes)} MB and {Mb(large.ActiveThenIdle.HeapBytes - large.Joined.HeapBytes)} MB. Buffers that a pool keeps after the activity are part of this; they must not grow with the connections.");
    Line($"- After churn (state 4, {churnWait} s after everyone has gone), live managed bytes above the baseline: {Mb(small.AfterChurn.HeapBytes - small.Baseline.HeapBytes)} MB and {Mb(large.AfterChurn.HeapBytes - large.Baseline.HeapBytes)} MB");
    Line($"- Silo, per room in state 2: {silo.PerConnection:N0} bytes");
    Line($"- State 3 deliveries that never arrived (at most 0.1% in all and half of any client's are tolerated): {small.MissingDeliveries:N0} of {small.ExpectedDeliveries:N0} and {large.MissingDeliveries:N0} of {large.ExpectedDeliveries:N0}; seen by the clients as gaps in the sequence numbers, which a real client repairs with a sync: {small.GappedDeliveries:N0} and {large.GappedDeliveries:N0}");

    if (gcdump is not null)
    {
        string smallDump = Path.Combine(gcdump, DumpName(small.Connections, gcdumpState, "gcdump"));
        string largeDump = Path.Combine(gcdump, DumpName(large.Connections, gcdumpState, "gcdump"));
        Line();
        HeapDump? smallHeap = null, largeHeap = null;
        if (dumpFailures.Count == 0 && File.Exists(smallDump) && File.Exists(largeDump))
        {
            try
            {
                smallHeap = HeapDump.Read(smallDump);
                largeHeap = HeapDump.Read(largeDump);
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                dumpFailures.Add($"a heap dump could not be read ({e.Message})");
            }
        }

        if (smallHeap is null || largeHeap is null)
        {
            Line($"- No attribution: {(dumpFailures.Count > 0 ? string.Join("; ", dumpFailures.Distinct()) : "a heap dump is missing")}.");
        }
        else
        {
            // The first gateway carries half of the connections.
            IReadOnlyDictionary<string, long> smallBuckets = HeapAttribution.Attribute(smallHeap.Types);
            IReadOnlyDictionary<string, long> largeBuckets = HeapAttribution.Attribute(largeHeap.Types);
            Line(gcdumpState == 4
                ? "Who owns the bytes in state 4, per connection that was on one gateway and has gone (slope between the two heap dumps):"
                : $"Who owns the bytes in state {gcdumpState}, per connection on one gateway (slope between the two heap dumps):");
            Line();
            Line("| Owner | Bytes per connection |");
            Line("|---|---|");
            double PerConnection(long smallBytes, long largeBytes) => Slope.Between(small.Connections / 2, smallBytes, large.Connections / 2, largeBytes).PerConnection;
            foreach (string bucket in HeapAttribution.Buckets)
            {
                Line($"| {bucket} | {PerConnection(smallBuckets[bucket], largeBuckets[bucket]):N0} |");
            }

            Line($"| **The dumps' own total** | **{PerConnection(smallHeap.TotalBytes, largeHeap.TotalBytes):N0}** |");
            Line();
            Line("Every object is counted at its own size, read from the dump files, so the rows add up to the total (each row is rounded).");
            Line("A type is counted under its own namespace, so the strings, arrays and tasks that belong to a library's objects are under \"Other\". Compare with the floor to see how much of \"Other\" comes with any WebSocket.");
        }
    }

    if (outFile is not null)
    {
        await File.WriteAllTextAsync(outFile, report.ToString());
    }

    return 0;
}

/// <summary>One run of the idle workload in fresh processes: one silo and two gateways that give every connection three claims.</summary>
static async Task<IdleStates> IdleRun(int connections, int roomsPerConnection, int inboxQos, int churnWait, string? gcdump, int gcdumpState, List<string> dumpFailures, Action<string> log)
{
    log($"Run with {connections:N0} connections:");
    await PortBudget.WaitForAsync(connections, log);   // before the servers take their ports
    int siloHttp = FreePort();
    int orleansGateway = FreePort();
    int[] gatewayHttp = [FreePort(), FreePort()];
    List<(string Name, Process Process)> processes = [("silo", Spawn($"silo --http {siloHttp} --silo-port {FreePort()} --gateway-port {orleansGateway}"))];
    try
    {
        await WaitForHealth(siloHttp);
        processes.Add(("first gateway", Spawn($"gateway --http {gatewayHttp[0]} --gateway-port {orleansGateway} --claims")));
        processes.Add(("second gateway", Spawn($"gateway --http {gatewayHttp[1]} --gateway-port {orleansGateway} --claims")));
        await Task.WhenAll(WaitForHealth(gatewayHttp[0]), WaitForHealth(gatewayHttp[1]));
        Func<int, Task>? afterSample = null;
        if (gcdump is not null)
        {
            int firstGateway = processes[1].Process.Id;
            afterSample = async state =>
            {
                if (state == gcdumpState && await DumpHeap(firstGateway, Path.Combine(gcdump, DumpName(connections, state, "gcdump")), "the first gateway", log) is string failure)
                {
                    dumpFailures.Add(failure);
                }
            };
        }

        IdleSetup setup = new(connections, roomsPerConnection, [.. gatewayHttp.Select(p => $"ws://127.0.0.1:{p}/mqtt")], gatewayHttp, siloHttp, afterSample, inboxQos, churnWait);
        return await IdleWorkload.RunAsync(setup, log);
    }
    catch (Exception e) when (processes.FirstOrDefault(p => p.Process.HasExited) is { Process: not null } gone)
    {
        throw new InvalidOperationException($"the {gone.Name} (process {gone.Process.Id}) exited during the run. {e.Message}", e);
    }
    finally
    {
        Kill(processes.Select(p => p.Process));
    }
}

/// <summary>Reads a heap dump; on failure, the dump is null and the reason says why it could not be read.</summary>
static (HeapDump? Dump, string? Failure) ReadDump(string path)
{
    try
    {
        return (HeapDump.Read(path), null);
    }
    catch (Exception e) when (e is InvalidDataException or IOException)
    {
        return (null, $"it could not be read ({e.Message})");
    }
}

/// <summary>
/// The file of a heap dump or of its report. The state is in the name, so that the dumps of two states can be kept in
/// one directory and compared: taking one never deletes another's.
/// </summary>
static string DumpName(int connections, int state, string extension) => $"gateway-{connections}-state{state}.{extension}";

/// <summary>
/// Takes a heap dump of a process with dotnet-gcdump to <paramref name="dump"/>, and saves its report beside it with the
/// extension .txt, for reading by eye: what the benchmark counts it reads from the dump itself, since the report's sizes
/// of strings and arrays are those of one object each. Returns what failed, or null. A failure never stops the run: the
/// report then says there is no dump.
/// </summary>
static async Task<string?> DumpHeap(int pid, string dump, string who, Action<string> log)
{
    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dump))!);   // a full path always has a directory
    string text = Path.ChangeExtension(dump, ".txt");
    File.Delete(dump);
    File.Delete(text);

    Stopwatch watch = Stopwatch.StartNew();
    (string? failure, _) = await RunTool(["collect", "-p", pid.ToString(CultureInfo.InvariantCulture), "-o", dump]);
    if (failure is not null)
    {
        return failure;
    }

    (failure, string report) = await RunTool(["report", dump]);
    if (failure is not null)
    {
        return failure;
    }

    await File.WriteAllTextAsync(text, report);
    log($"- Heap dump of {who} in {watch.Elapsed.TotalSeconds:F1} s: {dump}");
    return null;

    static async Task<(string? Failure, string Output)> RunTool(string[] arguments)
    {
        ProcessStartInfo start = new("dotnet-gcdump") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        string what = $"dotnet-gcdump {arguments[0]}";
        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (Exception e)
        {
            return ($"{what} could not be started ({e.Message})", "");
        }

        using (process)
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource limit = new(TimeSpan.FromMinutes(3));
            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return ($"{what} took more than three minutes", "");
            }

            return process.ExitCode == 0
                ? (null, await output)
                : ($"{what} exited with code {process.ExitCode} ({(await error).Trim()})", "");
        }
    }
}

// ---------------------------------------------------------------- the floor (step 0)

static async Task<int> RunFloor(int http, bool tls)
{
    WebApplicationBuilder builder = NewBuilder(http);
    if (tls)
    {
        X509Certificate2 certificate = SelfSignedCertificate();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, http, listen => listen.UseHttps(certificate)));
    }

    WebApplication app = builder.Build();
    FloorServer.Map(app);
    MapStats(app);
    await app.RunAsync();
    return 0;
}

/// <summary>RSA 2,048, CN=localhost. Exported to PKCS#12 and loaded again, because SslStream cannot use an ephemeral key on Windows.</summary>
static X509Certificate2 SelfSignedCertificate()
{
    using RSA key = RSA.Create(2048);
    CertificateRequest request = new("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    SubjectAlternativeNameBuilder names = new();
    names.AddDnsName("localhost");
    names.AddIpAddress(IPAddress.Loopback);
    request.CertificateExtensions.Add(names.Build());
    using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
}

static async Task<int> RunFloorBenchmark(int connections, int factor, bool tls, string? outFile)
{
    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    StringBuilder report = new();
    void Line(string text = "")
    {
        Console.WriteLine(text);
        report.AppendLine(text);
    }

    Line(Machine());
    FloorStates small, large;
    try
    {
        small = await FloorRun(connections, tls, Line);
        large = await FloorRun(connections * factor, tls, Line);
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"The floor run stopped: {e.Message}");
        return 1;
    }

    Fit Heap(Func<FloorStates, HeapSample> state) => Slope.Between(small.Connections, state(small).HeapBytes, large.Connections, state(large).HeapBytes);
    Fit WorkingSet(Func<FloorStates, HeapSample> state) => Slope.Between(small.Connections, state(small).WorkingSetBytes, large.Connections, state(large).WorkingSetBytes);
    void Row(string name, Func<FloorStates, HeapSample> state) =>
        Line($"| {name} | {Heap(state).PerConnection:N0} | {Mb(Heap(state).Fixed)} | {WorkingSet(state).PerConnection:N0} |");

    Line();
    Line($"The floor: a bare ASP.NET Core WebSocket endpoint (sub-protocol mqtt, keep-alive off, zero-byte read){(tls ? ", with TLS in Kestrel" : "")}. {small.Connections:N0} and {large.Connections:N0} idle connections.");
    Line();
    Line("| State | Live managed bytes per connection | Fixed (MB) | Working set per connection |");
    Line("|---|---|---|---|");
    Row("Connected", s => s.Connected);
    Row("Connected again, after churn", s => s.ConnectedAgain);
    Line();
    Line($"- After churn, live managed bytes above the baseline: {Mb(small.AfterChurn.HeapBytes - small.Baseline.HeapBytes)} MB and {Mb(large.AfterChurn.HeapBytes - large.Baseline.HeapBytes)} MB");

    if (outFile is not null)
    {
        await File.WriteAllTextAsync(outFile, report.ToString());
    }

    return 0;
}

/// <summary>One run of the floor workload against a fresh floor process.</summary>
static async Task<FloorStates> FloorRun(int connections, bool tls, Action<string> log)
{
    log($"Run with {connections:N0} connections:");
    await PortBudget.WaitForAsync(connections, log);   // before the servers take their ports
    int port = FreePort();
    Process server = Spawn($"floor --http {port}{(tls ? " --tls" : "")}");
    try
    {
        await WaitForHealth(port, tls ? "https" : "http");
        return await FloorWorkload.RunAsync(connections, $"{(tls ? "wss" : "ws")}://127.0.0.1:{port}/mqtt", port, log);
    }
    catch (Exception e) when (server.HasExited)
    {
        throw new InvalidOperationException($"the floor server (process {server.Id}) exited during the run. {e.Message}", e);
    }
    finally
    {
        Kill([server]);
    }
}

// ---------------------------------------------------------------- helpers

static string Machine() =>
    $"Machine: {RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical cores, {GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1L << 30)} GB RAM, .NET {Environment.Version}";

/// <summary>
/// The MQTT server the gateway is built on, with its version. It is read from what <c>GrainWire.Server</c> references and
/// not from a type, so that this benchmark builds unchanged against the last gateway on MQTTnet: the "before" side of
/// docs/benchmarks.md is that commit with this directory copied over its own.
/// </summary>
static string Transport()
{
    foreach (AssemblyName reference in typeof(GrainWireGatewayOptions).Assembly.GetReferencedAssemblies())
    {
        if (reference.Name is "MqttWire.Server" or "MQTTnet.Server")
        {
            string? version = Assembly.Load(reference).GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
            return $"{(reference.Name == "MqttWire.Server" ? "MqttWire" : "MQTTnet")} {version ?? "of an unknown version"}";
        }
    }

    return "an unknown MQTT server";
}

/// <summary>The gateway that is measured: its version, the commit it was built from when the build recorded one, and its MQTT server.</summary>
static string Code()
{
    string[] version = (typeof(GrainWireGatewayOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown").Split('+');
    string commit = version.Length > 1 ? $", commit {version[1][..Math.Min(7, version[1].Length)]}" : "";
    return $"GrainWire.Server {version[0]}{commit}, on {Transport()}";
}

static async Task<ProcessCounters[]> Counters(int[] ports)
{
    ProcessCounters[] result = new ProcessCounters[ports.Length];
    for (int i = 0; i < ports.Length; i++)
    {
        result[i] = await ProcessCounters.ReadAsync(ports[i]);
    }

    return result;
}

static ProcessCounters[] Used(ProcessCounters[] before, ProcessCounters[] after) => [.. after.Select((counters, i) => counters - before[i])];

static string Describe(ProcessCounters used) =>
    $"CPU {used.CpuMs / 1000:F1} s, {Mb(used.AllocatedBytes)} MB allocated, {used.Collections:N0} collections ({used.Gen2Collections:N0} of generation 2), {used.PauseMs:F0} ms paused";

static void AddLatency(List<Figure> figures, string name, (double P50, double P95, double P99, double Max) latency)
{
    figures.Add(new Figure($"{name} p50 (ms)", latency.P50));
    figures.Add(new Figure($"{name} p95 (ms)", latency.P95));
    figures.Add(new Figure($"{name} p99 (ms)", latency.P99));
    figures.Add(new Figure($"{name} max (ms)", latency.Max, "F0"));
}

static void AddCounters(List<Figure> figures, string name, ProcessCounters used)
{
    figures.Add(new Figure($"{name}: CPU (s)", used.CpuMs / 1000));
    figures.Add(new Figure($"{name}: allocated (MB)", used.AllocatedBytes / 1024.0 / 1024.0));
    figures.Add(new Figure($"{name}: collections", used.Collections, "N0"));
    figures.Add(new Figure($"{name}: collections of generation 2", used.Gen2Collections, "N0"));
    figures.Add(new Figure($"{name}: paused (ms)", used.PauseMs, "F0"));
}

/// <summary>For --look and --failing: what the dashboard answered and what the failing commands got, in the workload's report.</summary>
static void LookAndFailLines(DashboardLook? look, FailingCommands? failing, Action<string> line)
{
    if (look is not null)
    {
        (double P50, double P95, double P99, double Max) lists = look.Lists.Percentiles();
        (double P50, double P95, double P99, double Max) rooms = look.Rooms.Percentiles();
        line($"- Dashboard: {look.Lists.Count:N0} lists of rooms (p50 {lists.P50:F1} ms, max {lists.Max:F0} ms) and {look.Rooms.Count:N0} answers for {look.Room} (p50 {rooms.P50:F1} ms, max {rooms.Max:F0} ms); {look.Failed:N0} questions failed{(look.FirstFailure is string first ? $", the first with {first}" : "")}");
    }

    if (failing is not null)
    {
        line($"- Failing commands: {failing.Sent:N0} sent: {failing.Refused:N0} refused, as they should be; {failing.Unanswered:N0} without a reply; {failing.Accepted:N0} accepted (none should be)");
    }
}

static void AddLookAndFail(List<Figure> figures, DashboardLook? look, FailingCommands? failing)
{
    if (look is not null)
    {
        figures.Add(new Figure("Dashboard: lists answered", look.Lists.Count, "N0"));
        figures.Add(new Figure("Dashboard: list p50 (ms)", look.Lists.Percentiles().P50));
        figures.Add(new Figure("Dashboard: room answers", look.Rooms.Count, "N0"));
        figures.Add(new Figure("Dashboard: room p50 (ms)", look.Rooms.Percentiles().P50));
        figures.Add(new Figure("Dashboard: questions failed", look.Failed, "N0"));
    }

    if (failing is not null)
    {
        figures.Add(new Figure("Failing commands sent", failing.Sent, "N0"));
        figures.Add(new Figure("Failing commands without a reply", failing.Unanswered, "N0"));
        figures.Add(new Figure("Failing commands accepted", failing.Accepted, "N0"));
    }
}

static string Mb(double bytes) => (bytes / 1024.0 / 1024.0).ToString("F1", CultureInfo.InvariantCulture);

static void Kill(IEnumerable<Process> processes)
{
    foreach (Process process in processes)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already gone.
        }
    }
}

static async Task<long[]> Heaps(int[] ports)
{
    using HttpClient http = new();
    long[] result = new long[ports.Length];
    for (int i = 0; i < ports.Length; i++)
    {
        using JsonDocument document = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{ports[i]}/stats"));
        result[i] = document.RootElement.GetProperty("heapBytes").GetInt64();
    }

    return result;
}

static Process Spawn(string arguments, bool gcAdaptationOff = false)
{
    string self = Environment.ProcessPath!;
    bool isHost = Path.GetFileNameWithoutExtension(self).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
    ProcessStartInfo start = new(self, isHost ? $"\"{Path.Combine(AppContext.BaseDirectory, "GrainWire.Bench.dll")}\" {arguments}" : arguments)
    {
        UseShellExecute = false,
        RedirectStandardOutput = false,
    };
    if (gcAdaptationOff)
    {
        // AGENTS.md: bytes allocated are compared only between runs without the server collector's dynamic adaptation.
        start.Environment["DOTNET_GCDynamicAdaptationMode"] = "0";
    }

    return Process.Start(start)!;
}

static async Task WaitForHealth(int port, string scheme = "http")
{
    // Any certificate is accepted: the floor's https certificate is made at start-up.
    using HttpClient http = new(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator });
    DateTime deadline = DateTime.UtcNow.AddSeconds(90);
    while (true)
    {
        try
        {
            if ((await http.GetAsync($"{scheme}://127.0.0.1:{port}/health")).IsSuccessStatusCode)
            {
                return;
            }
        }
        catch (HttpRequestException)
        {
            // Not up yet.
        }

        if (DateTime.UtcNow > deadline)
        {
            throw new TimeoutException($"The server on port {port} did not start.");
        }

        await Task.Delay(250);
    }
}

static int FreePort()
{
    TcpListener listener = new(IPAddress.Loopback, 0);
    listener.Start();
    int port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
}
