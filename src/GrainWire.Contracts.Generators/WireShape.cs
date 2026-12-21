using Microsoft.CodeAnalysis;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// What a value is in JSON.
/// </summary>
internal enum WireKind
{
    /// <summary>Nothing can be said: <c>object</c>, <c>JsonElement</c>, a type with a converter of its own.</summary>
    Unknown,

    /// <summary><c>true</c> or <c>false</c>.</summary>
    Boolean,

    /// <summary>A string, or what is written as one: a date, a GUID.</summary>
    String,

    /// <summary>A number.</summary>
    Number,

    /// <summary>Bytes, written as one Base64 string.</summary>
    Bytes,

    /// <summary>An enum: numbers, or names with <c>JsonStringEnumConverter</c>.</summary>
    Enum,

    /// <summary>An array of <see cref="WireShape.Value"/>, or of anything when that is null.</summary>
    Array,

    /// <summary>An object with any keys and values of <see cref="WireShape.Value"/>, or of anything when that is null.</summary>
    Map,

    /// <summary>A <c>KeyValuePair</c>: an object with <c>key</c> (<see cref="WireShape.Key"/>) and <c>value</c>.</summary>
    Pair,

    /// <summary>An object with the members of its type.</summary>
    Object,

    /// <summary>A type parameter, which stands for itself.</summary>
    TypeParameter,
}

/// <summary>
/// The shape the default serializer (<c>System.Text.Json</c> with its web defaults) gives a value of a .NET type.
/// The TypeScript writer and the analyzer both go by it, so that what the analyzer lets through is what the
/// generated types say.
/// </summary>
/// <param name="Kind">What the value is in JSON.</param>
/// <param name="Value">The type of the elements of an array, or of the values of a map or a pair.</param>
/// <param name="Key">The type of the key of a pair.</param>
internal readonly record struct WireShape(WireKind Kind, ITypeSymbol? Value = null, ITypeSymbol? Key = null)
{
    private const string Serialization = "System.Text.Json.Serialization";

    /// <summary>
    /// The shape of a value of <paramref name="type"/> that is not null. A <c>Nullable&lt;T&gt;</c> has the shape of
    /// its <c>T</c>.
    /// </summary>
    /// <param name="type">The .NET type.</param>
    /// <returns>The shape.</returns>
    public static WireShape Of(ITypeSymbol type)
    {
        switch (type)
        {
            case ITypeParameterSymbol:
                return new WireShape(WireKind.TypeParameter);
            case IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte }:
                return new WireShape(WireKind.Bytes);
            case IArrayTypeSymbol array:
                return new WireShape(WireKind.Array, array.ElementType);
            case INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [ITypeSymbol value] }:
                return Of(value);
            case INamedTypeSymbol named:
                return OfNamed(named);
            default:
                return default; // dynamic, a pointer.
        }
    }

    /// <summary>
    /// The interface <paramref name="name"/> as <paramref name="type"/> is or implements it.
    /// </summary>
    private static INamedTypeSymbol? FindInterface(INamedTypeSymbol type, string containingNamespace, string name)
    {
        if (type.OriginalDefinition.Is(containingNamespace, name))
        {
            return type;
        }

        foreach (INamedTypeSymbol implemented in type.AllInterfaces)
        {
            if (implemented.OriginalDefinition.Is(containingNamespace, name))
            {
                return implemented;
            }
        }

        return null;
    }

    private static WireShape OfNamed(INamedTypeSymbol type)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
                return new WireShape(WireKind.Boolean);
            case SpecialType.System_Char or SpecialType.System_String or SpecialType.System_DateTime:
                return new WireShape(WireKind.String);
            case SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
                or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal:
                return new WireShape(WireKind.Number);
            case SpecialType.System_Object:
                return default;
        }

        if (type.TypeKind == TypeKind.Enum)
        {
            return new WireShape(WireKind.Enum);
        }

        if (type.IsTupleType || type.TypeKind is TypeKind.Delegate or TypeKind.Error or TypeKind.Pointer or TypeKind.FunctionPointer)
        {
            return default;
        }

        if (type.Is("System", "Guid") || type.Is("System", "DateTimeOffset") || type.Is("System", "DateOnly")
            || type.Is("System", "TimeOnly") || type.Is("System", "TimeSpan") || type.Is("System", "Uri")
            || type.Is("System", "Version"))
        {
            return new WireShape(WireKind.String);
        }

        if (type is { TypeArguments: [{ SpecialType: SpecialType.System_Byte }] }
            && (type.Is("System", "Memory`1") || type.Is("System", "ReadOnlyMemory`1")))
        {
            return new WireShape(WireKind.Bytes);
        }

        if (type is { TypeArguments: [ITypeSymbol key, ITypeSymbol value] } && type.Is("System.Collections.Generic", "KeyValuePair`2"))
        {
            return new WireShape(WireKind.Pair, value, key);
        }

        // A converter writes what it likes. The enum converter is the one whose output is known.
        if (type.FindAttribute(Serialization + ".JsonConverterAttribute") is not null)
        {
            return default;
        }

        INamedTypeSymbol? dictionary = FindInterface(type, "System.Collections.Generic", "IDictionary`2")
                                       ?? FindInterface(type, "System.Collections.Generic", "IReadOnlyDictionary`2");
        if (dictionary is not null)
        {
            // Whatever the key type, a JSON object has strings for keys.
            return new WireShape(WireKind.Map, dictionary.TypeArguments[1]);
        }

        if (FindInterface(type, "System.Collections", "IDictionary") is not null)
        {
            return new WireShape(WireKind.Map);
        }

        if (FindInterface(type, "System.Collections.Generic", "IEnumerable`1") is { } enumerable)
        {
            return new WireShape(WireKind.Array, enumerable.TypeArguments[0]);
        }

        if (FindInterface(type, "System.Collections", "IEnumerable") is not null)
        {
            return new WireShape(WireKind.Array);
        }

        // What is left of the framework's own types has no shape worth writing down: JsonElement, JsonNode, Type.
        for (INamespaceSymbol? root = type.ContainingNamespace; root is { IsGlobalNamespace: false }; root = root.ContainingNamespace)
        {
            if (root.ContainingNamespace is { IsGlobalNamespace: true } && root.Name == "System")
            {
                return default;
            }
        }

        return new WireShape(WireKind.Object);
    }
}
