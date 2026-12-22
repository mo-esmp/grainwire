#if GRAINWIRE_CLIENT
namespace GrainWire.Client.Internal;
#else
namespace GrainWire.Server.Internal;
#endif

/// <summary>What the next value of a <see cref="MessagePackReader"/> is, as its first byte says.</summary>
internal enum MessagePackKind : byte
{
    /// <summary>There are no more bytes.</summary>
    End,

    /// <summary>The byte 0xc1, which starts no value.</summary>
    Invalid,
    Nil,
    Boolean,

    /// <summary>Any integer form, from the fixints to int 64 and uint 64.</summary>
    Integer,

    /// <summary>A float 32 or a float 64, also when it holds a whole number.</summary>
    Float,
    String,
    Binary,
    Array,
    Map,

    /// <summary>Any extension type, timestamps among them.</summary>
    Extension,
}
