using System.Net;
using GrainWire.Internal;
using GrainWire.Storage;
using GrainWire.Tests.Support;
using Xunit.Abstractions;

namespace GrainWire.Tests;

/// <summary>What a look reads of a room's state (<see cref="RoomLook.Read"/>), on a summary made by hand and a clock the tests move.</summary>
public sealed class RoomLookReadTests
{
    private static readonly SiloAddress s_silo = SiloAddress.New(IPAddress.Loopback, 11111, 1);
    private static readonly DateTimeOffset s_start = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static RoomSummary Summary() => new(new FakeGrainContext(new RoomAddress("chess", "r1").ToGrainId()), "chess", stored: false, activeSince: 1);

    private static RoomDetails Read(RoomSummary summary, Func<object?> getState, IRoomSerializer serializer, TimeProvider time) =>
        RoomLook.Read(RoomOrder.Row(summary, s_silo, 1), summary, getState, serializer, time, new Dictionary<string, DateTimeOffset>(), Array.Empty<MemberRecord>(),
            static _ => (PresenceStatus.Online, 1), keptEvents: 0);

    [Fact]
    public void The_minute_a_large_state_is_held_back_begins_when_its_serialization_ends()
    {
        ManualTime time = new(s_start);
        RoomSummary summary = Summary();

        // A serialization that takes 59 seconds and gives more than is sent.
        SizedSerializer serializer = new(RoomLook.MaxStateBytes + 1, time, TimeSpan.FromSeconds(59));
        Assert.Equal(LookOutcome.StateTooLarge, Read(summary, static () => "state", serializer, time).Outcome);
        Assert.Equal(1, serializer.Calls);

        // 58 seconds after it ended, the state is still held back.
        time.Advance(TimeSpan.FromSeconds(58));
        RoomDetails held = Read(summary, static () => "state", serializer, time);
        Assert.Equal((LookOutcome.StateTooLarge, RoomLook.MaxStateBytes + 1), (held.Outcome, held.StateBytes));
        Assert.Equal(1, serializer.Calls);

        // A minute after it ended, it is serialized again.
        time.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(LookOutcome.StateTooLarge, Read(summary, static () => "state", serializer, time).Outcome);
        Assert.Equal(2, serializer.Calls);
    }

    [Fact]
    public void The_error_of_a_state_is_cut_to_500_characters_never_between_the_halves_of_a_pair()
    {
        string prefix = $"{typeof(InvalidOperationException).FullName}: ";

        // A character of two units at 499 and 500 of the error.
        string message = new string('e', RoomLook.MaxStateError - 1 - prefix.Length) + "\U0001F600" + new string('e', 100);
        RoomDetails cut = Read(Summary(), Throwing(new InvalidOperationException(message)), new JsonRoomSerializer(), new ManualTime(s_start));
        Assert.Equal(LookOutcome.StateFailed, cut.Outcome);
        Assert.Equal((prefix + message)[..(RoomLook.MaxStateError - 1)], cut.StateError);

        // One that fits is whole.
        RoomDetails whole = Read(Summary(), Throwing(new InvalidOperationException("short")), new JsonRoomSerializer(), new ManualTime(s_start));
        Assert.Equal(prefix + "short", whole.StateError);
    }

    private static Func<object?> Throwing(Exception exception) => () => throw exception;

    /// <summary>
    /// What a look allocates for a state that fails does not grow with the exception's message. In the collection that
    /// never runs beside another, so that no other test's allocations on this thread are counted.
    /// </summary>
    [Collection(MetricsAllocationCollection.Name)]
    public sealed class Allocation(ITestOutputHelper output)
    {
        [Fact]
        public void A_state_that_fails_with_a_long_message_costs_what_one_with_a_short_message_costs()
        {
            Func<object?> shortMessage = Throwing(new InvalidOperationException(new string('e', 1_000)));
            Func<object?> longMessage = Throwing(new InvalidOperationException(new string('e', 1_000_000)));
            JsonRoomSerializer serializer = new();
            ManualTime time = new(s_start);

            // Once first, so that the code is compiled and what it needs is created before the bytes are counted.
            Assert.Equal(Read(Summary(), shortMessage, serializer, time).StateError, Read(Summary(), longMessage, serializer, time).StateError);

            long shortBytes = Measure(shortMessage, serializer, time);
            long longBytes = Measure(longMessage, serializer, time);
            output.WriteLine($"{shortBytes} bytes for a message of 1,000 characters, {longBytes} for one of 1,000,000");

            Assert.Equal(shortBytes, longBytes);
        }

        /// <summary>The least a look allocated of a few tries: the runtime may allocate on this thread now and then, which only adds.</summary>
        private static long Measure(Func<object?> getState, IRoomSerializer serializer, TimeProvider time)
        {
            long least = long.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                RoomSummary summary = Summary();
                long before = GC.GetAllocatedBytesForCurrentThread();
                RoomDetails details = Read(summary, getState, serializer, time);
                long after = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(RoomLook.MaxStateError, details.StateError?.Length);
                least = Math.Min(least, after - before);
            }

            return least;
        }
    }

    /// <summary>A clock that moves only when a test moves it.</summary>
    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }

    /// <summary>Gives every value as so many bytes, and takes as long as the test says on its clock.</summary>
    private sealed class SizedSerializer(int bytes, ManualTime time, TimeSpan takes) : IRoomSerializer
    {
        public int Calls { get; private set; }

        public byte[]? Serialize(object? value)
        {
            Calls++;
            time.Advance(takes);
            return new byte[bytes];
        }

        public object? Deserialize(byte[] data, Type type) => throw new NotSupportedException();
    }
}
