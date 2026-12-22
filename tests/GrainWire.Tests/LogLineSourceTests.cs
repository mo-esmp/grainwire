using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace GrainWire.Tests;

/// <summary>
/// Reads every log line of the packages, as written in their sources (copied next to the tests by the build), and
/// fails for one that could write a room's id when the host has not asked for ids. A line names a room as
/// <c>{RoomType}/{Room}</c>, with the type as it is and the id through <c>LogIds.Room</c> (or a room log's
/// <c>Room()</c>), passes its exception through <c>Exception(...)</c>, and passes no id, key or address in any other
/// argument. Its message is a constant template, so that what it writes can be read here. Reading the sources finds a
/// new line on the day it is written, and the lines no test reaches.
/// </summary>
public sealed partial class LogLineSourceTests
{
    private static readonly HashSet<string> s_logMethods =
        ["Log", "LogTrace", "LogDebug", "LogInformation", "LogWarning", "LogError", "LogCritical"];

    // What a raw id is passed as today: a room's id, a room key "type/id", or a room address whose ToString is one.
    private static readonly HashSet<string> s_rawNames =
        ["RoomId", "roomId", "roomKey", "Key", "Id", "room", "Room", "address", "Address", "LogAddress", "attachments", "batch"];

    // Calls inside which an id is passed on purpose: they are what turns it into what a line may write.
    private static readonly HashSet<string> s_namingCalls = ["Room", "Exception", "TypeOf", "ForRoom"];

    // The lines that log an exception and name no room, with why they cannot: a room's failures are caught and
    // logged where the room is known. Their exceptions are logged as they are (docs/security.md, "Logs").
    private static readonly (string File, string Template)[] s_noRoom =
    [
        ("GrainWire.Server/Internal/Gateway.cs", "The connection authenticator failed."),      // before any room
        ("GrainWire.Server/Internal/Gateway.cs", "Could not close {ClientId}, whose token has expired."), // a connection
        ("GrainWire.Server/Internal/RequestPump.cs", "Unhandled error while processing a message from {ClientId}."),
        ("GrainWire.Server/Internal/RequestPump.cs", "Could not clean up after {ClientId}."),
        ("GrainWire.Server/Internal/LeaseRenewalService.cs", "Lease renewal failed."),          // each room's own is caught
        ("GrainWire.Server/Internal/LeaseRenewalService.cs", "Lease renewal canceled."),
        ("GrainWire.Dashboard/Internal/DashboardApi.cs", "A question of the GrainWire dashboard to the cluster failed"),
    ];

    [Fact]
    public void Every_line_that_names_a_room_writes_its_id_through_the_rule_and_its_exception_too()
    {
        List<string> faults = [.. Lines().SelectMany(Faults)];

        Assert.True(faults.Count == 0, string.Join(Environment.NewLine, faults));
    }

    [Fact]
    public void The_sources_were_read_and_hold_the_lines_this_rule_is_about()
    {
        List<LogLine> lines = Lines();

        // 41 lines name a room today: 14 of a room, 14 of its stored blocks and logs, 12 of the gateway and 1 of a rules
        // room. Fewer means the sources were not found, or a line stopped naming its room.
        Assert.True(lines.Count(line => line.Placeholders.Contains("Room")) >= 41, $"{lines.Count} log lines read");
        Assert.Contains(lines, line => line.File.EndsWith("Gateway.cs", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.File.EndsWith("CommandDedup.cs", StringComparison.Ordinal));
        Assert.All(s_noRoom, allowed => Assert.Contains(lines, line =>
            line.File.Replace('\\', '/') == allowed.File && line.Template?.StartsWith(allowed.Template, StringComparison.Ordinal) == true));
    }

    [Fact]
    public void A_line_that_writes_a_room_key_an_id_an_address_or_an_exception_as_it_is_is_found()
    {
        List<LogLine> lines = Parse("""
            class C
            {
                private const string Template = "Room {Room} failed.";

                void M(System.Exception ex, string roomKey, string roomId, RoomAddress room, LogLevel level)
                {
                    _log.LogError(ex, "Could not deliver a batch from room {Room}.", roomKey);
                    _log.LogError(_logIds.Exception(ex, room), "A call to room {RoomType}/{Room} failed.", room.Type, room.Id);
                    _log.LogWarning(ex, "A call to room {RoomType}/{Room} failed.", room.Type, _logIds.Room(room));
                    _log.LogInformation("Room {Address} is open.", room);
                    _log.Log(level, ex, "Room " + "{RoomType}/{Room} could not read a payload.", RoomType, LogIds.Room(LogAddress));
                    _log.LogWarning(Template, roomId);
                    const string local = "Room {RoomType}/{Room} failed.";
                    _log.LogWarning(local, room.Type, roomId.ToUpperInvariant());
                    _log.LogWarning($"Room {roomId} failed.");
                    _log.LogWarning(MakeTemplate(), 1);
                    _log.LogWarning("Block {Block} failed.", $"{roomKey}#1");
                    log.Logger.LogWarning(ex, "A block ({Block}) of room {RoomType}/{Room} could not be read.", 1, log.RoomType, log.Room());
                    _log.Log(level, LogIds.Exception(ex, LogAddress), "Room {RoomType}/{Room} could not read a payload.", RoomType, LogIds.Room(LogAddress));
                    log.Logger.LogWarning(log.Exception(ex), "A block ({Block}) of room {RoomType}/{Room} could not be read.", 1, log.RoomType, log.Room());
                    _log.LogWarning(_logIds.Exception(ex, attachments.Address), "Room {RoomType}/{Room}.", attachments.Address.Type, _logIds.Room(attachments.Address));
                    double unrelated = Math.Log(2);
                }
            }
            """);

        Assert.Equal(14, lines.Count);
        Assert.All(lines.Take(11), line => Assert.True(Faults(line).Any(), $"line {line.Line} was not found"));
        Assert.All(lines.Skip(11), line => Assert.Empty(Faults(line)));
    }

    private static IEnumerable<string> Faults(LogLine line)
    {
        string where = $"{line.File}:{line.Line}";
        IReadOnlyList<ArgumentSyntax> args = line.Call.ArgumentList.Arguments;
        if (args.Any(arg => arg.Expression is InterpolatedStringExpressionSyntax) && line.Template is null)
        {
            yield return $"{where}: the message is an interpolated string; write a template with placeholders.";
        }

        if (line.Template is null)
        {
            yield return $"{where}: the message is not a constant template this check can read.";
        }

        // Every argument, whatever its place: an id, a key or an address is passed only to what names it.
        foreach (ArgumentSyntax arg in args)
        {
            foreach (string raw in RawNames(arg.Expression))
            {
                yield return $"{where}: '{arg.Expression}' passes '{raw}', which holds a room's id.";
            }
        }

        if (line.Template is null)
        {
            yield break;
        }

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
        }

        // What comes before the template: the level of Log(...), and the exception. An exception's text can hold an
        // id wherever it is logged, so it goes through Exception(...), unless the line names no room and cannot.
        int first = line.Method == "Log" ? 1 : 0;
        bool noRoom = s_noRoom.Any(allowed =>
            line.File.Replace('\\', '/') == allowed.File && line.Template.StartsWith(allowed.Template, StringComparison.Ordinal));
        for (int i = first; i < line.TemplateIndex; i++)
        {
            ExpressionSyntax value = args[i].Expression;
            if (!noRoom && !IsCallOf(value, "Exception"))
            {
                yield return $"{where}: the exception is given as '{value}', not Exception(...).";
            }
        }
    }

    // Whether the expression is a call of a method of this name: LogIds.Room(...), _logIds.Exception(...), log.Room().
    private static bool IsCallOf(ExpressionSyntax value, string method) =>
        value is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } && access.Name.Identifier.Text == method;

    // The names in an argument that hold an id, outside the calls that name a room: room, roomKey, RoomId, batch.Room,
    // room.Id, attachments.Key, also inside a call or an interpolation. A member chain that ends in a room's type
    // (room.Type, attachments.Address.Type) holds none.
    private static IEnumerable<string> RawNames(ExpressionSyntax argument)
    {
        foreach (IdentifierNameSyntax name in argument.DescendantNodesAndSelf(node => !IsNamingCall(node)).OfType<IdentifierNameSyntax>())
        {
            // A name after a dot is judged with the chain it ends, from the chain's first name.
            if (!s_rawNames.Contains(name.Identifier.Text) || (name.Parent is MemberAccessExpressionSyntax member && member.Name == name))
            {
                continue;
            }

            // Climb the chain this name starts or is part of: a.b.c. The chain's last name says what is passed.
            ExpressionSyntax chain = name;
            while (chain.Parent is MemberAccessExpressionSyntax access && access.Expression == chain)
            {
                chain = access;
            }

            if (chain is MemberAccessExpressionSyntax { Name.Identifier.Text: "Type" or "RoomType" or "Length" or "Count" })
            {
                continue;
            }

            yield return chain.ToString();
        }
    }

    private static bool IsNamingCall(SyntaxNode? node) =>
        node is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } && s_namingCalls.Contains(access.Name.Identifier.Text);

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

        // The constant templates of the file, fields and locals, by name.
        Dictionary<string, string> constants = new(StringComparer.Ordinal);
        foreach (VariableDeclaratorSyntax declarator in tree.DescendantNodes().OfType<VariableDeclaratorSyntax>())
        {
            bool isConst = declarator.Parent?.Parent switch
            {
                FieldDeclarationSyntax field => field.Modifiers.Any(SyntaxKind.ConstKeyword),
                LocalDeclarationStatementSyntax local => local.IsConst,
                _ => false,
            };
            if (isConst && declarator.Initializer is { } initializer && Text(initializer.Value, constants) is { } text)
            {
                constants[declarator.Identifier.Text] = text;
            }
        }

        List<LogLine> lines = [];
        foreach (InvocationExpressionSyntax call in tree.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            // A logger's method: called on something whose name says it is a log (_log, log, log.Logger), not Math.Log.
            if (call.Expression is not MemberAccessExpressionSyntax access
                || !s_logMethods.Contains(access.Name.Identifier.Text)
                || !access.Expression.ToString().Contains("log", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IReadOnlyList<ArgumentSyntax> args = call.ArgumentList.Arguments;
            int index = -1;
            string? template = null;
            for (int i = 0; i < args.Count && template is null; i++)
            {
                template = Text(args[i].Expression, constants);
                index = template is null ? -1 : i;
            }

            List<string> placeholders = template is null ? [] : [.. Placeholder().Matches(template).Select(m => m.Groups[1].Value)];
            int line = call.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            lines.Add(new LogLine(file, line, access.Name.Identifier.Text, call, template, index, placeholders));
        }

        return lines;
    }

    // The text of a string literal, of literals joined with +, or of a constant of the file; null for anything else.
    private static string? Text(ExpressionSyntax expression, Dictionary<string, string> constants) => expression switch
    {
        LiteralExpressionSyntax literal when literal.IsKind(SyntaxKind.StringLiteralExpression) => literal.Token.ValueText,
        BinaryExpressionSyntax binary when binary.IsKind(SyntaxKind.AddExpression)
            && Text(binary.Left, constants) is { } left && Text(binary.Right, constants) is { } right => left + right,
        IdentifierNameSyntax name when constants.TryGetValue(name.Identifier.Text, out string? text) => text,
        MemberAccessExpressionSyntax member when constants.TryGetValue(member.Name.Identifier.Text, out string? text) => text,
        _ => null,
    };

    [GeneratedRegex(@"(?<!\{)\{([A-Za-z]+)(?:[:,][^}]*)?\}")]
    private static partial Regex Placeholder();

    private sealed record LogLine(string File, int Line, string Method, InvocationExpressionSyntax Call, string? Template, int TemplateIndex, List<string> Placeholders);
}
