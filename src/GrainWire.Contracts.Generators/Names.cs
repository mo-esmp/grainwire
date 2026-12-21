using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// The GrainWire types the generator and the analyzer look for, by name: they reference none of the packages.
/// </summary>
internal static class Names
{
    public const string RoomContractAttribute = "GrainWire.RoomContractAttribute";
    public const string RoomCommandAttribute = "GrainWire.RoomCommandAttribute";
    public const string RoomEventAttribute = "GrainWire.RoomEventAttribute";
    public const string ImplementsContractAttribute = "GrainWire.ImplementsContractAttribute";
    public const string RoomProxyAttribute = "GrainWire.Client.RoomProxyAttribute";
    public const string OnMessageAttribute = "GrainWire.OnMessageAttribute";
    public const string RoomTypeAttribute = "GrainWire.RoomTypeAttribute";

    /// <summary>
    /// C# type names in generated code: fully qualified, so that no <c>using</c> of the project can change what a
    /// name means, and with the <c>?</c> of a nullable reference type.
    /// </summary>
    public static readonly SymbolDisplayFormat Qualified = SymbolDisplayFormat.FullyQualifiedFormat.WithMiscellaneousOptions(
        SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
        | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    /// A namespace as C# that declares it: with <c>@</c> before a part that is a keyword, and without <c>global::</c>.
    /// </summary>
    public static readonly SymbolDisplayFormat Declared = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    /// <summary>
    /// <paramref name="name"/> as an identifier in generated code. A symbol's name is the bare word: a parameter
    /// written <c>@event</c> is named <c>event</c>, which is no identifier until the <c>@</c> is back.
    /// </summary>
    /// <param name="name">The name of a symbol.</param>
    /// <returns>The name, with <c>@</c> before a keyword.</returns>
    public static string Identifier(string name) =>
        SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || SyntaxFacts.GetContextualKeywordKind(name) != SyntaxKind.None
            ? "@" + name
            : name;

    /// <summary>
    /// True when <paramref name="type"/> is the type <paramref name="name"/> in <paramref name="containingNamespace"/>.
    /// </summary>
    /// <param name="type">The type to test.</param>
    /// <param name="containingNamespace">The full name of the namespace, such as <c>System.Threading.Tasks</c>.</param>
    /// <param name="name">The metadata name of the type, such as <c>Task`1</c>.</param>
    public static bool Is(this ITypeSymbol? type, string containingNamespace, string name) =>
        type is not null
        && type.MetadataName == name
        && type.ContainingType is null
        && type.ContainingNamespace is { IsGlobalNamespace: false } found
        && found.ToDisplayString() == containingNamespace;

    /// <summary>
    /// True when <paramref name="type"/> is an attribute class with the full name <paramref name="fullName"/>.
    /// </summary>
    /// <param name="type">The attribute's class.</param>
    /// <param name="fullName">One of the names above.</param>
    public static bool IsNamed(this INamedTypeSymbol? type, string fullName) =>
        type is not null
        && fullName.EndsWith(type.Name, StringComparison.Ordinal)
        && type.ToDisplayString() == fullName;

    /// <summary>
    /// Finds the attribute <paramref name="fullName"/> on <paramref name="symbol"/>.
    /// </summary>
    /// <param name="symbol">The symbol that may carry the attribute.</param>
    /// <param name="fullName">One of the names above.</param>
    /// <returns>The attribute, or <see langword="null"/> when the symbol does not have it.</returns>
    public static AttributeData? FindAttribute(this ISymbol symbol, string fullName)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass.IsNamed(fullName))
            {
                return attribute;
            }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="type"/> is <c>GrainWire.RoomGrain&lt;TState&gt;</c>, whatever its state type.
    /// </summary>
    /// <param name="type">The type to test.</param>
    public static bool IsRoomGrain(this ITypeSymbol? type) => type.Is("GrainWire", "RoomGrain`1");

    /// <summary>
    /// True when <paramref name="type"/> has <c>GrainWire.RoomGrain&lt;TState&gt;</c> among its base classes.
    /// </summary>
    /// <param name="type">The type to test.</param>
    public static bool DerivesFromRoomGrain(this INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (current.IsRoomGrain())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when <paramref name="name"/> can be a room type, a command name or an event name: 1 to 128 characters of
    /// <c>[A-Za-z0-9_.~-]</c>, the rule of <c>RoomAddress.IsValidSegment</c>.
    /// </summary>
    /// <param name="name">The name to test.</param>
    public static bool IsValidSegment(string? name)
    {
        if (name is null || name.Length is 0 or > 128)
        {
            return false;
        }

        foreach (char c in name)
        {
            bool valid = c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '~' or '-';
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }
}
