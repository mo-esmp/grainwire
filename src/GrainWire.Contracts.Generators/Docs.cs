using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrainWire.Contracts.Generators;

/// <summary>
/// Reads the summary of a symbol's XML documentation as one line of plain text, for a comment in TypeScript.
/// </summary>
internal static class Docs
{
    /// <summary>
    /// The summary of <paramref name="symbol"/>.
    /// </summary>
    /// <param name="symbol">The documented symbol.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>The text, or <see langword="null"/> when there is none.</returns>
    public static string? Summary(ISymbol symbol, CancellationToken cancellationToken) =>
        Element(symbol, cancellationToken)?.Element("summary") is { } summary ? Flatten(summary) : null;

    /// <summary>
    /// What the documentation of <paramref name="type"/> says about its parameter <paramref name="name"/>: where a
    /// positional record documents its properties.
    /// </summary>
    /// <param name="type">The record.</param>
    /// <param name="name">The parameter name.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>The text, or <see langword="null"/> when there is none.</returns>
    public static string? Parameter(ISymbol type, string name, CancellationToken cancellationToken)
    {
        if (Element(type, cancellationToken) is not { } member)
        {
            return null;
        }

        foreach (XElement parameter in member.Elements("param"))
        {
            if ((string?)parameter.Attribute("name") == name)
            {
                return Flatten(parameter);
            }
        }

        return null;
    }

    private static XElement? Element(ISymbol symbol, CancellationToken cancellationToken)
    {
        string? xml = symbol.GetDocumentationCommentXml(expandIncludes: false, cancellationToken: cancellationToken);
        if (string.IsNullOrWhiteSpace(xml))
        {
            xml = FromSource(symbol, cancellationToken);
        }

        if (xml is null)
        {
            return null;
        }

        try
        {
            return XElement.Parse(xml);
        }
        catch (XmlException)
        {
            // A comment that is not well-formed XML is the compiler's to report. It is left out here.
            return null;
        }
    }

    /// <summary>
    /// The documentation comment as it stands in the source. A project that writes no documentation file has the
    /// compiler read these comments as ordinary ones, and then the symbol has no documentation to give.
    /// </summary>
    private static string? FromSource(ISymbol symbol, CancellationToken cancellationToken)
    {
        // The property of a positional record is declared by a parameter, which has no comment of its own: the
        // record's comment describes it (see Parameter).
        if (symbol.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is not { } syntax
            || syntax is ParameterSyntax)
        {
            return null;
        }

        // A field is declared by a name inside its declaration, and the comment is on the declaration.
        SyntaxNode declaration = syntax.FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? syntax;
        StringBuilder xml = new();
        foreach (SyntaxTrivia trivia in declaration.GetLeadingTrivia())
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia))
            {
                continue;
            }

            string line = trivia.ToString();
            if (line.StartsWith("///", StringComparison.Ordinal))
            {
                xml.Append(line, 3, line.Length - 3).Append('\n');
            }
        }

        return xml.Length == 0 ? null : $"<member>{xml}</member>";
    }

    private static string? Flatten(XElement element)
    {
        StringBuilder text = new();
        Append(text, element);

        // One line: runs of white space, line breaks among them, become one space.
        StringBuilder line = new(text.Length);
        bool space = false;
        foreach (char c in text.ToString())
        {
            if (char.IsWhiteSpace(c))
            {
                space = line.Length > 0;
                continue;
            }

            if (space)
            {
                line.Append(' ');
                space = false;
            }

            line.Append(c);
        }

        // The text goes into a /** */ comment, which its own "*/" would end.
        return line.Length == 0 ? null : line.ToString().Replace("*/", "*\\/");
    }

    private static void Append(StringBuilder text, XElement element)
    {
        foreach (XNode node in element.Nodes())
        {
            switch (node)
            {
                case XText plain:
                    text.Append(plain.Value);
                    break;
                case XElement { IsEmpty: true } reference:
                    text.Append(Reference(reference));
                    break;
                case XElement { Name.LocalName: "para" or "br" or "list" or "item" or "term" or "description" or "code" } block:
                    text.Append(' ');
                    Append(text, block);
                    text.Append(' ');
                    break;
                case XElement inline:
                    Append(text, inline);
                    break;
            }
        }
    }

    /// <summary>
    /// The text an empty element such as <c>&lt;see cref="T:Chess.MoveRequest"/&gt;</c> stands for.
    /// </summary>
    private static string Reference(XElement element)
    {
        if ((string?)element.Attribute("langword") is { } word)
        {
            return word;
        }

        if ((string?)element.Attribute("name") is { } name)
        {
            return name;
        }

        if ((string?)element.Attribute("cref") is not { } cref)
        {
            return (string?)element.Attribute("href") ?? "";
        }

        // "M:Chess.IChessRoom.Move(Chess.MoveRequest)" is Move; "T:Chess.Page`1" is Page.
        int parameters = cref.IndexOf('(');
        if (parameters >= 0)
        {
            cref = cref.Substring(0, parameters);
        }

        cref = cref.Substring(cref.LastIndexOfAny(['.', ':']) + 1);
        int arity = cref.IndexOf('`');
        return arity >= 0 ? cref.Substring(0, arity) : cref;
    }
}
