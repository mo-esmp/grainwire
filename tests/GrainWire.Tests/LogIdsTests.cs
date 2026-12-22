using GrainWire.Internal;
using GrainWire.Tests.Support;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GrainWire.Tests;

/// <summary>The values that stand for room ids in log lines, and the stand-in for an exception whose text holds one.</summary>
public sealed class LogIdsTests
{
    private const string Id = "0123456789abcdef0123456789abcdef";
    private static readonly RoomAddress s_room = new("chess", Id);

    [Fact]
    public void A_value_is_the_first_8_bytes_of_the_HMAC_of_the_rooms_address_in_lowercase_hex_after_a_hash_sign()
    {
        // Worked out apart from GrainWire, as docs/security.md tells an operator to, so the recipe stays true.
        Assert.Equal("#271bbc039c4c0d20", new LogIds(new GrainWireLogOptions { IdKey = [.. Enumerable.Range(0, 32).Select(i => (byte)i)] }, "dev").Room(s_room));
    }

    [Fact]
    public void Without_a_key_the_key_is_the_SHA_256_of_the_label_and_the_ServiceId()
    {
        Assert.Equal("#08bf736b9d5b9398", new LogIds(new GrainWireLogOptions(), "dev").Room(s_room));
        Assert.Equal(Convert.FromHexString("9a70f05d5d9928bccb8c8855ed8336021cdc07ac5bbf14839e2c12f9fd04eee6"), LogIds.DefaultKey("dev"));
    }

    [Fact]
    public void Two_servers_of_one_service_agree_and_another_service_or_key_gives_another_value()
    {
        string value = new LogIds(new GrainWireLogOptions(), "service-a").Room(s_room);

        Assert.Equal(value, new LogIds(new GrainWireLogOptions(), "service-a").Room(s_room));
        Assert.NotEqual(value, new LogIds(new GrainWireLogOptions(), "service-b").Room(s_room));
        Assert.NotEqual(value, new LogIds(new GrainWireLogOptions { IdKey = new byte[32] }, "service-a").Room(s_room));
    }

    [Fact]
    public void The_same_id_in_another_room_type_and_another_id_give_other_values()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");

        Assert.NotEqual(ids.Room(s_room), ids.Room(new RoomAddress("checkers", Id)));
        Assert.NotEqual(ids.Room(s_room), ids.Room(new RoomAddress("chess", Id + "0")));
        Assert.Matches("^#[0-9a-f]{16}$", ids.Room(s_room));
    }

    [Fact]
    public void A_key_the_app_changes_after_it_was_read_changes_nothing()
    {
        byte[] key = new byte[32];
        LogIds ids = new(new GrainWireLogOptions { IdKey = key }, "dev");
        string value = ids.Room(s_room);

        key[0] = 1;

        Assert.Equal(value, ids.Room(s_room));
    }

    [Fact]
    public void A_user_channel_whose_player_id_is_long_and_not_ASCII_has_a_value_too()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");
        RoomAddress channel = new("$user", new string('\u00e9', 1_000) + "@example.com");

        Assert.Matches("^#[0-9a-f]{16}$", ids.Room(channel));
        Assert.NotEqual(ids.Room(channel), ids.Room(channel with { Id = channel.Id + "x" }));
    }

    [Fact]
    public void A_key_of_a_room_is_read_back_into_its_type_and_id()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");

        Assert.Equal(s_room, LogIds.Address("chess/" + Id));
        Assert.Equal("$user", LogIds.TypeOf("$user/a/b"));
        Assert.Equal(ids.Room(new RoomAddress("$user", "a/b")), ids.Room("$user/a/b"));
    }

    [Fact]
    public void With_raw_ids_the_id_is_written_and_exceptions_are_passed_on_as_they_are()
    {
        LogIds ids = new(new GrainWireLogOptions { RawIds = true }, "dev");
        InvalidOperationException exception = new($"Room chess/{Id} broke.");

        Assert.Equal(Id, ids.Room(s_room));
        Assert.Same(exception, ids.Exception(exception, s_room));
    }

    [Fact]
    public void An_exception_whose_text_does_not_hold_the_id_is_passed_on_as_it_is()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");
        InvalidOperationException exception = new("Nothing about the room.");

        Assert.Same(exception, ids.Exception(exception, s_room));
        Assert.Null(ids.Exception(null, s_room));
    }

    [Fact]
    public void An_exception_that_holds_the_id_anywhere_is_written_with_the_value_in_its_place_and_its_layout_kept()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");
        string value = ids.Room(s_room);
        Exception original = Thrown(() => throw new AggregateException(
            new TimeoutException($"No answer from gw-room-chess/{Id} in 30 s."),
            new InvalidOperationException("inner", new IOException($"Key {Id} not found."))));

        Exception logged = ids.Exception(original, s_room)!;

        Assert.IsType<RedactedException>(logged);
        Assert.DoesNotContain(Id, logged.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Id, logged.Message, StringComparison.Ordinal);
        Assert.Contains($"gw-room-chess/{value}", logged.ToString(), StringComparison.Ordinal);
        Assert.Contains($"Key {value} not found.", logged.ToString(), StringComparison.Ordinal);
        Assert.StartsWith("System.AggregateException: ", logged.ToString(), StringComparison.Ordinal);
        Assert.Equal(original.ToString().Replace(Id, value, StringComparison.Ordinal), logged.ToString());
        Assert.Equal(original.StackTrace, logged.StackTrace);
        Assert.Equal(original.HResult, logged.HResult);
        Assert.Null(logged.InnerException);
    }

    [Fact]
    public void A_short_id_is_replaced_where_it_follows_its_type_and_nowhere_else()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");
        RoomAddress room = new("chess", "7");
        Exception original = Thrown(() => throw new InvalidOperationException("Room chess/7 failed at step 7 of 17."));

        Exception logged = ids.Exception(original, room)!;

        Assert.StartsWith($"Room chess/{ids.Room(room)} failed at step 7 of 17.", logged.Message, StringComparison.Ordinal);
        Exception unrelated = Thrown(() => throw new InvalidOperationException("Step 7 of 17."));
        Assert.Same(unrelated, ids.Exception(unrelated, room));

        // Another room whose id starts the same way is not this one; a full stop after the address ends a sentence.
        Exception other = Thrown(() => throw new InvalidOperationException("Rooms chess/70 and chess/7.5 failed."));
        Assert.Same(other, ids.Exception(other, room));
        Exception both = Thrown(() => throw new InvalidOperationException("Rooms chess/70 and chess/7. failed; see gw-room-chess/7"));
        Assert.StartsWith($"Rooms chess/70 and chess/{ids.Room(room)}. failed; see gw-room-chess/{ids.Room(room)}", ids.Exception(both, room)!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_exception_whose_text_cannot_be_read_is_logged_as_one_that_says_so()
    {
        LogIds ids = new(new GrainWireLogOptions(), "dev");

        Exception logged = ids.Exception(new UnreadableException(), s_room)!;

        Assert.IsType<RedactedException>(logged);
        Assert.Contains("could not be read", logged.ToString(), StringComparison.Ordinal);
        Assert.Contains(typeof(UnreadableException).FullName!, logged.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_shorter_than_32_bytes_stops_the_host_and_says_how_to_make_one()
    {
        ServiceCollection services = new();
        LogIds.Register(services);
        services.Configure<GrainWireLogOptions>(o => o.IdKey = new byte[31]);
        using ServiceProvider provider = services.BuildServiceProvider();

        OptionsValidationException refused = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<GrainWireLogOptions>>().Value);

        Assert.Contains("has 31 bytes", refused.Message, StringComparison.Ordinal);
        Assert.Contains("openssl rand -base64 32", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_options_are_read_from_configuration_with_the_key_in_base64()
    {
        byte[] key = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GrainWire:Logging:IdKey"] = Convert.ToBase64String(key),
            ["GrainWire:Logging:RawIds"] = "false",
        }).Build();
        ServiceCollection services = new();
        services.AddSingleton(Options.Create(new Orleans.Configuration.ClusterOptions { ServiceId = "dev" }));
        LogIds.Register(services);
        services.Configure<GrainWireLogOptions>(configuration.GetSection("GrainWire:Logging"));
        using ServiceProvider provider = services.BuildServiceProvider();

        Assert.Equal("#271bbc039c4c0d20", provider.GetRequiredService<LogIds>().Room(s_room));
    }

    [Fact]
    public void Registering_twice_as_a_silo_with_a_gateway_does_registers_one_check()
    {
        ServiceCollection services = new();
        LogIds.Register(services);
        LogIds.Register(services);

        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<GrainWireLogOptions>));
        Assert.Single(services, d => d.ServiceType == typeof(LogIds));
    }

    private static Exception Thrown(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("Nothing was thrown.");
    }
}
