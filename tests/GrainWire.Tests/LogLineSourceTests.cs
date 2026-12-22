using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrainWire.Tests;

/// <summary>
/// Reads every log line of the packages, as written in their sources (copied next to the tests by the build), and
/// fails for one that would write a room's id when the host has not asked for ids. A line names a room as
/// <c>{RoomType}/{Room}</c>, with the type as it is and the id through <c>LogIds.Room</c>, and passes the exception it
/// logs through <c>LogIds.Exception</c>. Reading the sources finds a new line on the day it is written, and the lines
/// no test reaches.
/// </summary>
public sealed partial class LogLineSourceTests
{
    private static readonly HashSet<string> s_logMethods =
        ["Log", "LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical"];

    // What a raw id is passed as today: a room's id, a room key "type/id", or a room address whose ToString is one.
    private static readonly HashSet<string> s_rawNames =
        ["RoomId", "roomId", "roomKey", "Key", "Id", "room", "Room", "address", "Address", "LogAddress", "attachments"];

    [Fact]
    public void Every_line_that_names_a_room_writes_its_id_through_the_rule_and_its_exception_too()
    {
        List<LogLine> lines = Lines();
        List<string> faults = [];
        foreach (LogLine line in lines)
        {
            faults.AddRange(Faults(line));
        }

        Assert.True(faults.Count == 0, string.Join(Environment.NewLine, faults));
    }

    [Fact]
    public void The_sources_were_read_and_hold_the_lines_this_rule_is_about()
    {
        List<LogLine> lines = Lines();

        // 27 lines name a room today: 14 of a room, 12 of the gateway and 1 of a rules room. Fewer means the sources
        // were not found, or a line stopped naming its room.
        Assert.True(lines.Count(line => line.Placeholders.Contains("Room")) >= 27, $"{lines.Count} log lines read");
        Assert.Contains(lines, line => line.File.EndsWith("Gateway.cs", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.File.EndsWith("RoomGrain.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void A_line_that_writes_a_room_key_an_id_an_address_or_an_exception_as_it_is_is_found()
    {
        List<LogLine> lines = Parse("""
            class C
            {
                void M(System.Exception ex, string roomKey, RoomAddress room, LogLevel level)
                {
                    _log.LogError(ex, "Could not deliver a batch from room {Room}.", roomKey);
                    _log.LogError(_logIds.Exception(ex, room), "A call to room {RoomType}/{Room} failed.", room.Type, room.Id);
                    _log.LogWarning(ex, "A call to room {RoomType}/{Room} failed.", room.Type, _logIds.Room(room));
                    _log.LogInformation("Room {Address} is open.", room);
                    _log.Log(level, ex, "Room " + "{RoomType}/{Room} could not read a payload.", RoomType, LogIds.Room(LogAddress));
                    _log.Log(level, LogIds.Exception(ex, LogAddress), "Room {RoomType}/{Room} could not read a payload.", RoomType, LogIds.Room(LogAddress));
                }
            }
            """);

        Assert.Equal(6, lines.Count);
        Assert.All(lines.Take(5), line => Assert.NotEmpty(Faults(line)));
        Assert.Empty(Faults(lines[5]));
    }

    private static IEnumerable<string> Faults(LogLine line)
    {
        string where = $"{line.File}:{line.Line}";
        IReadOnlyList<ArgumentSyntax> args = line.Call.ArgumentList.Arguments;
        if (line.Placeholders.Contains("Room") && !line.Template.Contains("{RoomType}/{Room}", StringComparison.Ordinal))
        {
            yield return $"{where}: a line names a room as {{RoomType}}/{{Room}}.";
        }

        foreach (string name in line.Placeholders.Where(p => p.Contains("Room", StringComparison.Ordinal) && p is not ("Room" or "RoomType")))
        {
            yield return $"{where}: {{{name}}} is not a way a line names a room; use {{RoomType}}/{{Room}}.";
        }

        for (int i = 0; i < line.Placeholders.Count && line.TemplateIndex + 1 + i < args.Count; i++)
        {
            ExpressionSyntax value = args[line.TemplateIndex + 1 + i].Expression;
            if (line.Placeholders[i] == "Room" && !IsCallOf(value, "Room"))
            {
                yield return $"{where}: {{Room}} is given '{value}', not LogIds.Room(...).";
            }
            else if (line.Placeholders[i] != "Room" && IsRaw(value))
            {
                yield return $"{where}: {{{line.Placeholders[i]}}} is given '{value}', which holds a room's id.";
            }
        }

        // What comes before the template: the level of Log(...), and the exception, which in a line about a room goes
        // through LogIds.Exception, since an exception's text can hold the id as well.
        int first = line.Method == "Log" ? 1 : 0;
        for (int i = first; i < line.TemplateIndex; i++)
        {
            ExpressionSyntax value = args[i].Expression;
            if (line.Placeholders.Contains("Room") && !IsCallOf(value, "Exception"))
            {
                yield return $"{where}: the exception is given as '{value}', not LogIds.Exception(...).";
            }
        }
    }

    // Whether the expression is a call of a method of this name: LogIds.Room(...), _logIds.Exception(...).
    private static bool IsCallOf(ExpressionSyntax value, string method) =>
        value is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } && access.Name.Identifier.Text == method;

    // An id, a key or an address passed as it is, not through a call: room, roomKey, RoomId, batch.Room, room.Id,
    // attachments.Key. A room's type (room.Type, LogIds.TypeOf(...)) is not one.
    private static bool IsRaw(ExpressionSyntax value) => value switch
    {
        IdentifierNameSyntax name => s_rawNames.Contains(name.Identifier.Text),
        MemberAccessExpressionSyntax access => access.Name.Identifier.Text is not "Type" && s_rawNames.Contains(access.Name.Identifier.Text),
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.Text: "ToString" } access } => IsRaw(access.Expression),
        _ => false,
    };

    private static List<LogLine> Lines()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "sources");
        Assert.True(Directory.Exists(root), $"The sources are not next to the tests: {root}");
        List<LogLine> lines = [];
        foreach (string file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            lines.AddRange(Parse(File.ReadAllText(file), Path.GetRelativePath(root, file)));
        }

        return lines;
    }

    private static List<LogLine> Parse(string source, string file = "test.cs")
    {
        SyntaxNode tree = CSharpSyntaxTree.ParseText(source).GetRoot();
        List<LogLine> lines = [];
        foreach (InvocationExpressionSyntax call in tree.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax access || !s_logMethods.Contains(access.Name.Identifier.Text))
            {
                continue;
            }

            IReadOnlyList<ArgumentSyntax> args = call.ArgumentList.Arguments;
            int index = -1;
            string? template = null;
            for (int i = 0; i < args.Count && template is null; i++)
            {
                template = Text(args[i].Expression);
                index = i;
            }

            if (template is null)
            {
                continue;
            }

            List<string> placeholders = [.. Placeholder().Matches(template).Select(m => m.Groups[1].Value)];
            int line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            lines.Add(new LogLine(file, line, access.Name.Identifier.Text, call, template, index, placeholders));
        }

        return lines;
    }

    // The text of a string literal, or of literals joined with +; null for anything else.
    private static string? Text(ExpressionSyntax expression) => expression switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression)
            && Text(binary.Left) is { } left && Text(binary.Right) is { } right => left + right,
        _ => null,
    };

    [GeneratedRegex(@"(?<!\{)\{([A-Za-z]+)(?:[:,][^}]*)?\}")]
    private static partial Regex Placeholder();

    private sealed record LogLine(string File, int Line, string Method, InvocationExpressionSyntax Call, string Template, int TemplateIndex, List<string> Placeholders);
}
