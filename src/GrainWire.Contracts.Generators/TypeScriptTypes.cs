using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// A type declared in the TypeScript file.
/// </summary>
/// <param name="Name">The TypeScript name.</param>
/// <param name="Key">The full name of the .NET type: two declarations with one name and two keys are a clash.</param>
/// <param name="Text">The declaration.</param>
internal sealed record TsDeclaration(string Name, string Key, string Text);

/// <summary>
/// Maps .NET types to TypeScript as the default serializer writes them: <c>System.Text.Json</c> with its web
/// defaults, which is what <c>JsonRoomSerializer</c> and both clients use unless the app changes it.
/// </summary>
/// <param name="cancellationToken">Stops the mapping.</param>
internal sealed class TypeScriptTypes(CancellationToken cancellationToken)
{
    private const string Serialization = "System.Text.Json.Serialization";

    // The values of System.Text.Json.Serialization.JsonIgnoreCondition that matter here.
    private const int Always = 1;
    private const int WhenWritingDefault = 2;
    private const int WhenWritingNull = 3;

    // By the full name of the .NET type. A null value is a type whose declaration is being written: a type that
    // refers to itself finds its name here and goes no further.
    private readonly Dictionary<string, TsDeclaration?> _declarations = new(StringComparer.Ordinal);

    /// <summary>
    /// The types that the mapped types needed declared.
    /// </summary>
    public IEnumerable<TsDeclaration> Declarations => _declarations.Values.Where(declaration => declaration is not null)!;

    /// <summary>
    /// The TypeScript type of a value of <paramref name="type"/>, with <c>| null</c> when it may be null.
    /// </summary>
    /// <param name="type">The .NET type.</param>
    /// <returns>The TypeScript type.</returns>
    public string Map(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [ITypeSymbol value] })
        {
            return OrNull(MapNotNull(value));
        }

        string mapped = MapNotNull(type);
        return !type.IsValueType && type.NullableAnnotation == NullableAnnotation.Annotated ? OrNull(mapped) : mapped;
    }

    /// <summary>
    /// The TypeScript type of what a client receives as a whole: a command's result, an event's data, the view.
    /// A null there is not written at all (the message has no <c>d</c>), so the browser client hands the app
    /// <c>undefined</c>, where a null inside the data arrives as <c>null</c>.
    /// </summary>
    /// <param name="type">The .NET type.</param>
    /// <returns>The TypeScript type.</returns>
    public string MapReceived(ITypeSymbol type)
    {
        const string OrNullSuffix = " | null";
        string mapped = Map(type);
        return IsNullable(type) && mapped.EndsWith(OrNullSuffix, StringComparison.Ordinal)
            ? mapped.Substring(0, mapped.Length - OrNullSuffix.Length) + " | undefined"
            : mapped;
    }

    /// <summary>
    /// True when a value of <paramref name="type"/> may be null, so that a member of that type may be left out.
    /// </summary>
    /// <param name="type">The .NET type.</param>
    public static bool IsNullable(ITypeSymbol type) =>
        type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
        || (!type.IsValueType && type.NullableAnnotation == NullableAnnotation.Annotated);

    private static string OrNull(string type) => type == "unknown" ? type : type + " | null";

    private static string ArrayOf(string element) => element.Contains(" | ") ? $"({element})[]" : element + "[]";

    private string MapNotNull(ITypeSymbol type)
    {
        cancellationToken.ThrowIfCancellationRequested();
        WireShape shape = WireShape.Of(type);
        switch (shape.Kind)
        {
            case WireKind.TypeParameter:
                return type.Name;
            case WireKind.Boolean:
                return "boolean";
            case WireKind.String or WireKind.Bytes:
                return "string";
            case WireKind.Number:
                return "number";
            case WireKind.Array:
                return shape.Value is null ? "unknown[]" : ArrayOf(Map(shape.Value));
            case WireKind.Map:
                return shape.Value is null ? "{ [key: string]: unknown }" : $"{{ [key: string]: {Map(shape.Value)} }}";
            case WireKind.Pair when shape is { Key: { } key, Value: { } value }:
                return $"{{ key: {Map(key)}; value: {Map(value)} }}";
            case WireKind.Enum when type is INamedTypeSymbol enumType:
                return Declare(enumType, () => EnumText(enumType, HasStringEnumConverter(enumType)));
            case WireKind.Object when type is INamedTypeSymbol named:
                string name = Declare(named.OriginalDefinition, () => ObjectText(named.OriginalDefinition));
                return named.TypeArguments.Length == 0 ? name : $"{name}<{string.Join(", ", named.TypeArguments.Select(Map))}>";
            default:
                return "unknown";
        }
    }

    private string Declare(INamedTypeSymbol definition, Func<string> text)
    {
        string key = definition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (!_declarations.ContainsKey(key))
        {
            _declarations[key] = null;
            _declarations[key] = new TsDeclaration(definition.Name, key, text());
        }

        return definition.Name;
    }

    private static bool IsStringEnumConverter(AttributeData? converter) =>
        converter is { ConstructorArguments: [{ Value: INamedTypeSymbol named }] }
        && (named.Is(Serialization, "JsonStringEnumConverter") || named.Is(Serialization, "JsonStringEnumConverter`1"));

    private static bool HasStringEnumConverter(ISymbol symbol) =>
        IsStringEnumConverter(symbol.FindAttribute(Serialization + ".JsonConverterAttribute"));

    private static IEnumerable<IFieldSymbol> EnumFields(INamedTypeSymbol type) =>
        type.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue);

    private static string EnumNames(INamedTypeSymbol type)
    {
        IEnumerable<string> names = EnumFields(type).Select(field =>
            field.FindAttribute(Serialization + ".JsonStringEnumMemberNameAttribute") is { ConstructorArguments: [{ Value: string named }] }
                ? named
                : field.Name);
        string union = string.Join(" | ", names.Select(Quote));
        return union.Length == 0 ? "never" : union;
    }

    private string EnumText(INamedTypeSymbol type, bool asNames)
    {
        StringBuilder text = new();
        AppendComment(text, "", Docs.Summary(type, cancellationToken));
        if (asNames)
        {
            return text.Append("export type ").Append(type.Name).Append(" = ").Append(EnumNames(type)).Append(';').ToString();
        }

        // An object and a type of one name, so that code can write Color.Red and the type takes only the values.
        text.Append("export const ").Append(type.Name).Append(" = {");
        bool any = false;
        foreach (IFieldSymbol field in EnumFields(type))
        {
            text.Append(any ? ", " : " ").Append(field.Name).Append(": ")
                .Append(Convert.ToString(field.ConstantValue, CultureInfo.InvariantCulture));
            any = true;
        }

        text.Append(any ? " } as const;\n" : "} as const;\n");

        // Flags combine, so any number may arrive.
        bool flags = type.FindAttribute("System.FlagsAttribute") is not null;
        return text.Append("export type ").Append(type.Name).Append(" = ")
            .Append(flags || !any ? "number" : $"(typeof {type.Name})[keyof typeof {type.Name}]").Append(';').ToString();
    }

    private string ObjectText(INamedTypeSymbol type)
    {
        StringBuilder text = new();
        AppendComment(text, "", Docs.Summary(type, cancellationToken));
        text.Append("export interface ").Append(type.Name);
        if (type.TypeParameters.Length > 0)
        {
            text.Append('<').Append(string.Join(", ", type.TypeParameters.Select(parameter => parameter.Name))).Append('>');
        }

        text.Append(" {\n");
        foreach (ISymbol member in SerializedMembers(type))
        {
            ITypeSymbol memberType = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;
            string name = member.FindAttribute(Serialization + ".JsonPropertyNameAttribute") is { ConstructorArguments: [{ Value: string named }] }
                ? named
                : CamelCase(member.Name);
            string mapped = member.FindAttribute(Serialization + ".JsonConverterAttribute") switch
            {
                null => Map(memberType),
                { } converter when IsStringEnumConverter(converter) && EnumOf(memberType) is { } enumType =>
                    IsNullable(memberType) ? OrNull(EnumNames(enumType)) : EnumNames(enumType),
                _ => "unknown",
            };

            // Left out when it is null: by the sender, who may, or by the serializer, which is told to. Not a
            // member the serializer insists on reading: without its key, null or not, the payload is refused.
            bool required = member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true }
                            || member.FindAttribute(Serialization + ".JsonRequiredAttribute") is not null;
            bool optional = !required && (IsNullable(memberType) || IgnoreCondition(member) is WhenWritingDefault or WhenWritingNull);
            string? summary = Docs.Summary(member, cancellationToken)
                              ?? (member.IsImplicitlyDeclared || type.IsRecord ? Docs.Parameter(type, member.Name, cancellationToken) : null);
            AppendComment(text, "  ", summary);
            text.Append("  ").Append(IsIdentifier(name) ? name : Quote(name)).Append(optional ? "?: " : ": ").Append(mapped).Append(";\n");
        }

        return text.Append('}').ToString();
    }

    private static INamedTypeSymbol? EnumOf(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [ITypeSymbol value] })
        {
            type = value;
        }

        return type is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType ? enumType : null;
    }

    /// <summary>
    /// The members the serializer writes, base class first: public properties that can be read, and what
    /// <c>[JsonInclude]</c> adds. Not what <c>[JsonIgnore]</c> always leaves out.
    /// </summary>
    private static List<ISymbol> SerializedMembers(INamedTypeSymbol type)
    {
        List<INamedTypeSymbol> chain = [];
        if (type.TypeKind == TypeKind.Interface)
        {
            chain.AddRange(type.AllInterfaces.Reverse());
            chain.Add(type);
        }
        else
        {
            for (INamedTypeSymbol? current = type; current is { SpecialType: not (SpecialType.System_Object or SpecialType.System_ValueType) }; current = current.BaseType)
            {
                chain.Insert(0, current);
            }
        }

        List<ISymbol> members = [];
        foreach (INamedTypeSymbol declaring in chain)
        {
            foreach (ISymbol member in declaring.GetMembers())
            {
                if (member.IsStatic || member.DeclaredAccessibility != Accessibility.Public || !IsSerialized(member))
                {
                    continue;
                }

                // A property that hides or overrides one of a base class takes its place.
                int hidden = members.FindIndex(earlier => earlier.Name == member.Name);
                if (hidden >= 0)
                {
                    members[hidden] = member;
                }
                else
                {
                    members.Add(member);
                }
            }
        }

        return members;
    }

    /// <summary>
    /// The <c>JsonIgnoreCondition</c> of the member's <c>[JsonIgnore]</c>, or <see langword="null"/> without one.
    /// </summary>
    private static int? IgnoreCondition(ISymbol member)
    {
        if (member.FindAttribute(Serialization + ".JsonIgnoreAttribute") is not { } ignore)
        {
            return null;
        }

        foreach (KeyValuePair<string, TypedConstant> argument in ignore.NamedArguments)
        {
            if (argument.Key == "Condition" && argument.Value.Value is int condition)
            {
                return condition;
            }
        }

        return Always; // [JsonIgnore] alone.
    }

    private static bool IsSerialized(ISymbol member)
    {
        if (member.FindAttribute(Serialization + ".JsonExtensionDataAttribute") is not null)
        {
            return false;
        }

        if (IgnoreCondition(member) == Always)
        {
            return false;
        }

        bool included = member.FindAttribute(Serialization + ".JsonIncludeAttribute") is not null;
        return member switch
        {
            IPropertySymbol { IsIndexer: false } property =>
                included || property.GetMethod is { DeclaredAccessibility: Accessibility.Public },
            IFieldSymbol { IsImplicitlyDeclared: false } => included,
            _ => false,
        };
    }

    /// <summary>
    /// Writes <paramref name="summary"/> as a documentation comment, when there is one.
    /// </summary>
    /// <param name="text">Where to write.</param>
    /// <param name="indent">The indentation of the line.</param>
    /// <param name="summary">The text, already one line.</param>
    public static void AppendComment(StringBuilder text, string indent, string? summary)
    {
        if (summary is not null)
        {
            text.Append(indent).Append("/** ").Append(summary).Append(" */\n");
        }
    }

    /// <summary>
    /// Writes <paramref name="value"/> as a string literal.
    /// </summary>
    /// <param name="value">The text.</param>
    /// <returns>The literal, in double quotes.</returns>
    public static string Quote(string value)
    {
        StringBuilder quoted = new(value.Length + 2);
        quoted.Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"' or '\\':
                    quoted.Append('\\').Append(c);
                    break;
                case < ' ' or '\u2028' or '\u2029':
                    quoted.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    quoted.Append(c);
                    break;
            }
        }

        return quoted.Append('"').ToString();
    }

    private static bool IsIdentifier(string name)
    {
        if (name.Length == 0 || char.IsDigit(name[0]))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '$'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The camelCase of <c>JsonNamingPolicy.CamelCase</c>, step for step: <c>WhiteMs</c> is <c>whiteMs</c>, and
    /// <c>URLValue</c> is <c>urlValue</c>.
    /// </summary>
    /// <param name="name">The name of the .NET member.</param>
    /// <returns>The name the serializer writes.</returns>
    public static string CamelCase(string name)
    {
        if (name.Length == 0 || !char.IsUpper(name[0]))
        {
            return name;
        }

        char[] chars = name.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (i == 1 && !char.IsUpper(chars[i]))
            {
                break;
            }

            bool hasNext = i + 1 < chars.Length;

            // The last capital of a run starts the next word: it stays, unless a space follows it.
            if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
            {
                if (chars[i + 1] == ' ')
                {
                    chars[i] = char.ToLowerInvariant(chars[i]);
                }

                break;
            }

            chars[i] = char.ToLowerInvariant(chars[i]);
        }

        return new string(chars);
    }
}
