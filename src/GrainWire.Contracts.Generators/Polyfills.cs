// The types below exist in .NET, but not in netstandard2.0, which the compiler requires of a generator. The C#
// compiler only needs to find them by name.
namespace System.Runtime.CompilerServices
{
    /// <summary>
    /// Lets this assembly declare records and init-only setters.
    /// </summary>
    internal static class IsExternalInit;
}

namespace System
{
    /// <summary>
    /// Lets this assembly use list patterns, which the compiler writes in terms of this type.
    /// </summary>
    internal readonly struct Index(int value, bool fromEnd = false)
    {
        // A position from the end is kept as its complement, which is negative.
        private readonly int _value = fromEnd ? ~value : value;

        public static implicit operator Index(int value) => new(value);

        public int GetOffset(int length) => _value < 0 ? _value + length + 1 : _value;
    }
}
