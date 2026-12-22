using System.Buffers.Binary;

#if GRAINWIRE_CLIENT
namespace GrainWire.Client.Internal;
#else
namespace GrainWire.Server.Internal;
#endif

/// <summary>
/// The format bytes of MessagePack, and writers that put the smallest form of an integer or a header at the start of
/// a span. A writer returns how many bytes it wrote, and throws when the span is too short for them.
/// </summary>
internal static class MessagePackCode
{
    /// <summary>The most bytes an integer or a header takes.</summary>
    public const int MaxHeaderLength = 9;

    /// <summary>The most entries a map or an array has with a header of one byte.</summary>
    public const int MaxFixCount = 15;

    /// <summary>The most bytes a string has with a header of one byte.</summary>
    public const int MaxFixStringLength = 31;

    public const byte PositiveFixIntMax = 0x7f;
    public const byte FixMap = 0x80;
    public const byte FixArray = 0x90;
    public const byte FixString = 0xa0;
    public const byte Nil = 0xc0;

    /// <summary>The one byte that starts no value.</summary>
    public const byte NeverUsed = 0xc1;

    public const byte False = 0xc2;
    public const byte True = 0xc3;
    public const byte Binary8 = 0xc4;
    public const byte Binary16 = 0xc5;
    public const byte Binary32 = 0xc6;
    public const byte Extension8 = 0xc7;
    public const byte Extension16 = 0xc8;
    public const byte Extension32 = 0xc9;
    public const byte Float32 = 0xca;
    public const byte Float64 = 0xcb;
    public const byte UInt8 = 0xcc;
    public const byte UInt16 = 0xcd;
    public const byte UInt32 = 0xce;
    public const byte UInt64 = 0xcf;
    public const byte Int8 = 0xd0;
    public const byte Int16 = 0xd1;
    public const byte Int32 = 0xd2;
    public const byte Int64 = 0xd3;
    public const byte FixExtension1 = 0xd4;
    public const byte FixExtension2 = 0xd5;
    public const byte FixExtension4 = 0xd6;
    public const byte FixExtension8 = 0xd7;
    public const byte FixExtension16 = 0xd8;
    public const byte String8 = 0xd9;
    public const byte String16 = 0xda;
    public const byte String32 = 0xdb;
    public const byte Array16 = 0xdc;
    public const byte Array32 = 0xdd;
    public const byte Map16 = 0xde;
    public const byte Map32 = 0xdf;
    public const byte NegativeFixIntMin = 0xe0;

    /// <summary>The kind of value a format byte starts. <see cref="NeverUsed"/> is <see cref="MessagePackKind.Invalid"/>.</summary>
    public static MessagePackKind KindOf(byte code) => code switch
    {
        <= PositiveFixIntMax or >= NegativeFixIntMin => MessagePackKind.Integer,
        < FixArray => MessagePackKind.Map,
        < FixString => MessagePackKind.Array,
        < Nil => MessagePackKind.String,
        Nil => MessagePackKind.Nil,
        NeverUsed => MessagePackKind.Invalid,
        False or True => MessagePackKind.Boolean,
        <= Binary32 => MessagePackKind.Binary,
        <= Extension32 => MessagePackKind.Extension,
        <= Float64 => MessagePackKind.Float,
        <= Int64 => MessagePackKind.Integer,
        <= FixExtension16 => MessagePackKind.Extension,
        <= String32 => MessagePackKind.String,
        <= Array32 => MessagePackKind.Array,
        _ => MessagePackKind.Map,
    };

    /// <summary>How many bytes <see cref="WriteInteger(Span{byte}, long)"/> writes for a value.</summary>
    public static int IntegerLength(long value) => value switch
    {
        >= 0 => value switch
        {
            <= PositiveFixIntMax => 1,
            <= byte.MaxValue => 2,
            <= ushort.MaxValue => 3,
            <= uint.MaxValue => 5,
            _ => 9,
        },
        >= -32 => 1,
        >= sbyte.MinValue => 2,
        >= short.MinValue => 3,
        >= int.MinValue => 5,
        _ => 9,
    };

    /// <summary>Writes an integer in its smallest form: of the uint family from 0 up, of the int family below.</summary>
    public static int WriteInteger(Span<byte> destination, long value)
    {
        if (value >= 0)
        {
            return WriteInteger(destination, (ulong)value);
        }

        switch (value)
        {
            case >= -32:
                destination[0] = unchecked((byte)value);
                return 1;
            case >= sbyte.MinValue:
                destination[1] = unchecked((byte)value);
                destination[0] = Int8;
                return 2;
            case >= short.MinValue:
                BinaryPrimitives.WriteInt16BigEndian(destination[1..], (short)value);
                destination[0] = Int16;
                return 3;
            case >= int.MinValue:
                BinaryPrimitives.WriteInt32BigEndian(destination[1..], (int)value);
                destination[0] = Int32;
                return 5;
            default:
                BinaryPrimitives.WriteInt64BigEndian(destination[1..], value);
                destination[0] = Int64;
                return 9;
        }
    }

    /// <summary>Writes an integer in its smallest form, for the values that a <see cref="long"/> cannot hold too.</summary>
    public static int WriteInteger(Span<byte> destination, ulong value)
    {
        switch (value)
        {
            case <= PositiveFixIntMax:
                destination[0] = (byte)value;
                return 1;
            case <= byte.MaxValue:
                destination[1] = (byte)value;
                destination[0] = UInt8;
                return 2;
            case <= ushort.MaxValue:
                BinaryPrimitives.WriteUInt16BigEndian(destination[1..], (ushort)value);
                destination[0] = UInt16;
                return 3;
            case <= uint.MaxValue:
                BinaryPrimitives.WriteUInt32BigEndian(destination[1..], (uint)value);
                destination[0] = UInt32;
                return 5;
            default:
                BinaryPrimitives.WriteUInt64BigEndian(destination[1..], value);
                destination[0] = UInt64;
                return 9;
        }
    }

    /// <summary>Writes a float 64: always 9 bytes.</summary>
    public static int WriteDouble(Span<byte> destination, double value)
    {
        BinaryPrimitives.WriteDoubleBigEndian(destination[1..], value);
        destination[0] = Float64;
        return 9;
    }

    /// <summary>How many bytes <see cref="WriteStringHeader"/> writes for a string of that many UTF-8 bytes.</summary>
    public static int StringHeaderLength(int byteCount) => byteCount switch
    {
        <= MaxFixStringLength => 1,
        <= byte.MaxValue => 2,
        <= ushort.MaxValue => 3,
        _ => 5,
    };

    /// <summary>Writes the header of a string. <paramref name="byteCount"/> counts its UTF-8 bytes.</summary>
    public static int WriteStringHeader(Span<byte> destination, int byteCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCount);
        switch (byteCount)
        {
            case <= MaxFixStringLength:
                destination[0] = (byte)(FixString | byteCount);
                return 1;
            case <= byte.MaxValue:
                destination[1] = (byte)byteCount;
                destination[0] = String8;
                return 2;
            default:
                return WriteWideHeader(destination, String16, String32, byteCount);
        }
    }

    /// <summary>Writes the header of a map of <paramref name="count"/> keys, each with its value.</summary>
    public static int WriteMapHeader(Span<byte> destination, int count) =>
        WriteContainerHeader(destination, FixMap, Map16, Map32, count);

    /// <summary>Writes the header of an array of <paramref name="count"/> elements.</summary>
    public static int WriteArrayHeader(Span<byte> destination, int count) =>
        WriteContainerHeader(destination, FixArray, Array16, Array32, count);

    private static int WriteContainerHeader(Span<byte> destination, byte fix, byte code16, byte code32, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > MaxFixCount)
        {
            return WriteWideHeader(destination, code16, code32, count);
        }

        destination[0] = (byte)(fix | count);
        return 1;
    }

    private static int WriteWideHeader(Span<byte> destination, byte code16, byte code32, int count)
    {
        if (count <= ushort.MaxValue)
        {
            BinaryPrimitives.WriteUInt16BigEndian(destination[1..], (ushort)count);
            destination[0] = code16;
            return 3;
        }

        BinaryPrimitives.WriteUInt32BigEndian(destination[1..], (uint)count);
        destination[0] = code32;
        return 5;
    }
}
