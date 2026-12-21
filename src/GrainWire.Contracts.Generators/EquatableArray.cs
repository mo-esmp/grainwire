using System.Collections;
using System.Collections.Immutable;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// An immutable array that is equal to another with equal items. A generator's models must compare by value: the
/// compiler runs a step again only when its input is not equal to the one before, and an
/// <see cref="ImmutableArray{T}"/> compares by reference.
/// </summary>
/// <typeparam name="T">The item type.</typeparam>
/// <param name="items">The items.</param>
internal readonly struct EquatableArray<T>(ImmutableArray<T> items) : IEquatable<EquatableArray<T>>, IEnumerable<T>
    where T : IEquatable<T>
{
    private readonly ImmutableArray<T> _items = items;

    /// <summary>
    /// The number of items.
    /// </summary>
    public int Count => _items.IsDefault ? 0 : _items.Length;

    /// <summary>
    /// Gets the item at <paramref name="index"/>.
    /// </summary>
    /// <param name="index">The position of the item.</param>
    public T this[int index] => _items[index];

    /// <inheritdoc />
    public bool Equals(EquatableArray<T> other)
    {
        if (Count != other.Count)
        {
            return false;
        }

        for (int i = 0; i < Count; i++)
        {
            if (!_items[i].Equals(other._items[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is EquatableArray<T> other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        int hash = 17;
        for (int i = 0; i < Count; i++)
        {
            hash = unchecked((hash * 31) + _items[i].GetHashCode());
        }

        return hash;
    }

    /// <inheritdoc />
    public IEnumerator<T> GetEnumerator() =>
        ((IEnumerable<T>)(_items.IsDefault ? ImmutableArray<T>.Empty : _items)).GetEnumerator();

    /// <inheritdoc />
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>
/// Makes an <see cref="EquatableArray{T}"/> of a sequence.
/// </summary>
internal static class EquatableArray
{
    /// <summary>
    /// Copies <paramref name="items"/> into an array that compares by value.
    /// </summary>
    /// <typeparam name="T">The item type.</typeparam>
    /// <param name="items">The items.</param>
    /// <returns>The array.</returns>
    public static EquatableArray<T> ToEquatableArray<T>(this IEnumerable<T> items)
        where T : IEquatable<T> => new(items.ToImmutableArray());
}
