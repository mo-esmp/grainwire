namespace GrainWire.Bench.Tests;

public class LoadOptionsTests
{
    private static readonly LoadOptions s_defaults = new(Rooms: 5000, Members: 1000, Seconds: 30);

    [Fact]
    public void The_defaults_run_both_workloads_once_at_one_command_per_room_every_five_seconds()
    {
        Assert.Null(s_defaults.Problem());
        Assert.True(s_defaults.SmallRooms);
        Assert.True(s_defaults.BigRoom);
        Assert.Equal(5000, s_defaults.PeriodMs);
        Assert.Equal("", s_defaults.GatewayArguments);
    }

    [Theory]
    [InlineData(2, 2500)]
    [InlineData(4, 1250)]
    public void The_rate_divides_the_time_between_two_commands_of_a_room(int rate, int periodMs)
    {
        Assert.Equal(periodMs, (s_defaults with { Rate = rate }).PeriodMs);
    }

    [Fact]
    public void Only_names_the_one_workload_that_runs()
    {
        LoadOptions small = s_defaults with { Only = "small" };
        LoadOptions big = s_defaults with { Only = "big" };
        Assert.True(small.SmallRooms);
        Assert.False(small.BigRoom);
        Assert.False(big.SmallRooms);
        Assert.True(big.BigRoom);
    }

    [Fact]
    public void A_run_needs_a_port_for_every_connection_and_for_the_big_rooms_half_that_reconnects()
    {
        Assert.Equal(10_000 + 1_500, s_defaults.Connections);
        Assert.Equal(10_000, (s_defaults with { Only = "small" }).Connections);
        Assert.Equal(1_500, (s_defaults with { Only = "big" }).Connections);
    }

    [Fact]
    public void Only_the_limits_that_were_asked_for_are_passed_to_the_gateways()
    {
        Assert.Equal(" --max-outgoing-queue 250", (s_defaults with { MaxOutgoingQueue = 250 }).GatewayArguments);
        Assert.Equal(" --max-outgoing-bytes 262144", (s_defaults with { MaxOutgoingBytes = 262_144 }).GatewayArguments);
        Assert.Equal(" --max-outgoing-queue 250 --max-outgoing-bytes 262144", (s_defaults with { MaxOutgoingQueue = 250, MaxOutgoingBytes = 262_144 }).GatewayArguments);
    }

    [Fact]
    public void Options_the_benchmark_cannot_run_with_are_named()
    {
        Assert.Contains("--only", (s_defaults with { Only = "both" }).Problem());
        Assert.Contains("--rate", (s_defaults with { Rate = 0 }).Problem());
        Assert.Contains("--rate", (s_defaults with { Rate = 5001 }).Problem());
        Assert.Contains("--inbox-qos", (s_defaults with { InboxQos = 3 }).Problem());
        Assert.Contains("--runs", (s_defaults with { Runs = 0 }).Problem());
        Assert.Contains("--members", (s_defaults with { Members = 1 }).Problem());
        Assert.Contains("--max-outgoing-queue", (s_defaults with { MaxOutgoingQueue = -1 }).Problem());
    }

    [Fact]
    public void The_defaults_neither_look_nor_fail()
    {
        Assert.False(s_defaults.Look);
        Assert.False(s_defaults.Failing);
        Assert.Null(s_defaults.GcDump);
        Assert.Equal("", s_defaults.FirstGatewayArguments);
    }

    [Fact]
    public void Look_without_the_dashboard_is_refused()
    {
        LoadOptions look = s_defaults with { Look = true };
        Assert.Contains("--look", look.Problem(dashboardBuilt: false));
        Assert.Null(look.Problem(dashboardBuilt: true));
    }

    [Fact]
    public void Failing_does_not_need_the_dashboard()
    {
        Assert.Null((s_defaults with { Failing = true }).Problem(dashboardBuilt: false));
    }

    [Fact]
    public void Only_the_first_gateway_maps_the_dashboard_and_only_when_someone_looks()
    {
        LoadOptions look = s_defaults with { Look = true, MaxOutgoingQueue = 250 };
        Assert.Equal(" --max-outgoing-queue 250 --dashboard", look.FirstGatewayArguments);
        Assert.Equal(" --max-outgoing-queue 250", look.GatewayArguments);
        Assert.Equal(" --max-outgoing-queue 250", (look with { Look = false }).FirstGatewayArguments);
    }

    [Fact]
    public void Only_a_run_in_MessagePack_has_the_gateways_offer_it()
    {
        Assert.False(s_defaults.UsesMessagePack);
        LoadOptions messagePack = s_defaults with { Format = "msgpack", MaxOutgoingBytes = 262_144 };
        Assert.True(messagePack.UsesMessagePack);
        Assert.Equal(" --max-outgoing-bytes 262144 --message-pack", messagePack.GatewayArguments);
        Assert.Equal(" --max-outgoing-bytes 262144 --message-pack", messagePack.FirstGatewayArguments);
    }

    [Fact]
    public void MessagePack_is_refused_when_this_version_of_the_repository_has_none()
    {
        LoadOptions messagePack = s_defaults with { Format = "msgpack" };
        Assert.Contains("--format msgpack", messagePack.Problem(dashboardBuilt: true, messagePackBuilt: false));
        Assert.Null(messagePack.Problem(dashboardBuilt: true, messagePackBuilt: true));
        Assert.Null(s_defaults.Problem(dashboardBuilt: true, messagePackBuilt: false));
    }

    [Theory]
    [InlineData("--format", "MSGPACK")]
    [InlineData("--format", "cbor")]
    [InlineData("--format")]
    [InlineData("--format", "--look")]
    public void A_format_that_is_not_known_or_missing_is_refused(params string[] options)
    {
        Assert.Contains("--format", LoadOptions.FromArguments(["run", .. options]).Problem(dashboardBuilt: true, messagePackBuilt: true));
    }

    [Fact]
    public void Run_without_options_takes_the_defaults()
    {
        Assert.Equal(s_defaults, LoadOptions.FromArguments(["run"]));
    }

    [Fact]
    public void The_options_of_run_are_read_from_its_arguments()
    {
        LoadOptions options = LoadOptions.FromArguments(
            ["run", "--rooms", "200", "--members", "100", "--seconds", "5", "--runs", "3", "--only", "small", "--rate", "2",
                "--inbox-qos", "1", "--look", "--failing", "--gcdump", "dumps", "--format", "msgpack", "--out", "report.md"]);
        Assert.Equal(new LoadOptions(200, 100, 5, 3, "small", 2, InboxQos: 1, Look: true, Failing: true, GcDump: "dumps", Format: "msgpack"), options);
    }

    [Theory]
    [InlineData("--gcdump")]
    [InlineData("--gcdump", "--failing")]
    public void A_gcdump_without_a_directory_is_refused(params string[] options)
    {
        LoadOptions parsed = LoadOptions.FromArguments(["run", .. options]);
        Assert.Contains("--gcdump", parsed.Problem());
    }

    [Theory]
    [InlineData("--rooms")]
    [InlineData("--rooms", "--look")]
    [InlineData("--seconds", "--failing")]
    [InlineData("--max-outgoing-bytes")]
    public void A_number_option_without_its_value_is_refused(params string[] options)
    {
        LoadOptions parsed = LoadOptions.FromArguments(["run", .. options]);
        Assert.Contains(options[0], parsed.Problem(dashboardBuilt: true));
    }

    [Fact]
    public void The_silos_dump_is_named_after_its_set_and_its_run_so_that_sets_in_one_directory_keep_their_dumps()
    {
        Assert.Equal("silo-run1.gcdump", s_defaults.SiloDumpName(run: 1, gcAdaptationOff: false));
        Assert.Equal("silo-failing-look-run2.gcdump", (s_defaults with { Look = true, Failing = true }).SiloDumpName(run: 2, gcAdaptationOff: false));
        Assert.Equal("silo-look-run1.gcdump", (s_defaults with { Look = true }).SiloDumpName(run: 1, gcAdaptationOff: false));
        Assert.Equal("silo-failing-gc-adaptation-off-run3.gcdump", (s_defaults with { Failing = true }).SiloDumpName(run: 3, gcAdaptationOff: true));
    }
}
