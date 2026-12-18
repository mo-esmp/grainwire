using System.Reflection;

namespace GrainWire.Dashboard.Internal;

/// <summary>
/// The page's files: a fixed set, embedded in the assembly under <c>page/</c>, each with its content type, read once.
/// Each is mapped by its own name, so nothing is looked up by a path from a request.
/// </summary>
internal sealed class PageFiles
{
    /// <summary>The file served at the page's own address.</summary>
    public const string IndexName = "index.html";

    private const string Prefix = "page/";

    // Read when the dashboard is first mapped; a fault of the build is then the same exception each time it is asked for.
    private static readonly Lazy<PageFiles> s_embedded = new(static () => Load(typeof(PageFiles).Assembly));

    private PageFiles(IReadOnlyList<PageFile> files)
    {
        Files = files;
        Index = files.FirstOrDefault(static file => file.Name == IndexName)
            ?? throw new InvalidOperationException($"The dashboard's page has no {IndexName}.");
    }

    /// <summary>The files embedded in this assembly.</summary>
    /// <exception cref="InvalidOperationException">The embedded files cannot be served; see <see cref="Load"/>.</exception>
    public static PageFiles Embedded => s_embedded.Value;

    /// <summary>Every file, in the order of their names.</summary>
    public IReadOnlyList<PageFile> Files { get; }

    /// <summary>The page itself.</summary>
    public PageFile Index { get; }

    /// <summary>Reads the files an assembly embeds under <c>page/</c>.</summary>
    /// <exception cref="InvalidOperationException">
    /// A file has a type the page does not serve, or a name that is not a plain path, or there is no <see cref="IndexName"/>:
    /// a fault of the build, found when the dashboard is mapped.
    /// </exception>
    private static PageFiles Load(Assembly assembly)
    {
        List<PageFile> files = [];
        foreach (string resource in assembly.GetManifestResourceNames())
        {
            // MSBuild names a file in a folder with the folder separator of the machine that built it.
            string name = resource.Replace('\\', '/');
            if (!name.StartsWith(Prefix, StringComparison.Ordinal))
            {
                continue;
            }

            name = name[Prefix.Length..];
            if (name.Length == 0 || name.Contains("..", StringComparison.Ordinal) || !name.All(IsPlain))
            {
                throw new InvalidOperationException($"The dashboard's page file \"{name}\" has a name that cannot be served.");
            }

            using Stream stream = assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException($"The dashboard's page file \"{name}\" cannot be read.");
            using MemoryStream content = new();
            stream.CopyTo(content);
            files.Add(new PageFile(name, ContentTypeOf(name), content.ToArray()));
        }

        files.Sort(static (x, y) => string.CompareOrdinal(x.Name, y.Name));
        return new PageFiles(files);
    }

    private static bool IsPlain(char c) => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/';

    private static string ContentTypeOf(string name) => Path.GetExtension(name) switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        _ => throw new InvalidOperationException($"The dashboard's page file \"{name}\" has a type that is not served."),
    };
}

/// <summary>One file of the page.</summary>
/// <param name="Name">Its path under the page's address, such as <c>index.html</c>.</param>
/// <param name="ContentType">Its content type.</param>
/// <param name="Content">Its bytes.</param>
internal sealed record PageFile(string Name, string ContentType, byte[] Content);
