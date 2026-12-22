using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using GrainWire.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Orleans.Configuration;

namespace GrainWire.Dashboard.Internal;

/// <summary>
/// The dashboard's endpoints (design 6.8): the page, and the API under <c>api/v1/</c>, <c>GET</c> only. Every answer of
/// the API is JSON marked <c>no-store</c> and names the silos that did not answer; it is kept by the
/// <see cref="AnswerCache"/> under its question, so viewers of the same thing cost what one costs. Every response carries
/// the page's content security policy and <c>nosniff</c>, and every endpoint is behind <see cref="DashboardAccess"/>.
/// </summary>
/// <param name="inspector">Asks the silos.</param>
/// <param name="cache">Keeps the answers.</param>
/// <param name="access">Decides who may use the dashboard.</param>
/// <param name="cluster">The cluster's id, from Orleans' options.</param>
/// <param name="loggers">Makes the logger of the category <c>GrainWire.Dashboard</c>.</param>
/// <param name="logIds">How log lines name rooms, so that a room's page says how to find its lines.</param>
internal sealed class DashboardApi(ClusterInspector inspector, AnswerCache cache, DashboardAccess access, IOptions<ClusterOptions> cluster,
    ILoggerFactory loggers, LogIds logIds)
{
    /// <summary>The page's content security policy: nothing from another site, and no inline script or style.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    /// <summary>The rooms a list returns when the question does not say.</summary>
    public const int DefaultRooms = 100;

    /// <summary>The problems a list returns when the question does not say.</summary>
    public const int DefaultProblems = 50;

    private const string Json = "application/json; charset=utf-8";
    private const string ProblemJson = "application/problem+json; charset=utf-8";

    private static readonly DashboardAnswer s_closed = Failure(new ApiFailure(
        "The GrainWire dashboard is closed.",
        StatusCodes.Status403Forbidden,
        "Outside the Development environment the dashboard needs an authorization requirement: " +
        "MapGrainWireDashboard(...).RequireAuthorization(...), or AllowAnonymousAccess when it is protected in another way."));

    private static readonly DashboardAnswer s_tooMany = Failure(new ApiFailure(
        "Too many questions at once.",
        StatusCodes.Status503ServiceUnavailable,
        $"{AnswerCache.MaxAnswers} questions are being asked of the cluster at once; this one was not asked. Ask again in a moment."));

    private static readonly DashboardAnswer s_failed = Failure(new ApiFailure(
        "The cluster could not be asked.",
        StatusCodes.Status503ServiceUnavailable,
        "The question failed on this host. Its log has the first such failure."));

    private static readonly DashboardAnswer s_stopping = Failure(new ApiFailure(
        "The host is stopping.",
        StatusCodes.Status503ServiceUnavailable,
        "The dashboard's host is stopping, so the question was not answered. Ask again once it runs."));

    // The names of the orders, in the order of RoomSort's values.
    private static readonly string[] s_sorts = ["attention", "members", "commands", "newest"];

    private readonly string _clusterId = cluster.Value.ClusterId ?? "";
    private readonly ILogger _log = loggers.CreateLogger("GrainWire.Dashboard");
    private int _failureLogged;

    /// <summary>Maps every endpoint into <paramref name="group"/>, each behind <see cref="DashboardAccess"/>.</summary>
    /// <param name="group">The dashboard's route group, whose conventions apply to all its endpoints.</param>
    /// <exception cref="InvalidOperationException">The page embedded in the assembly cannot be served.</exception>
    public void Map(IEndpointRouteBuilder group)
    {
        ArgumentNullException.ThrowIfNull(group);
        PageFiles page = PageFiles.Embedded;

        // The page's address with and without its trailing slash is one route: the handler tells the two apart.
        group.MapGet("/", Guard(context => PageAsync(context, page.Index))).WithDisplayName("GrainWire dashboard: page");
        foreach (PageFile file in page.Files)
        {
            group.MapGet("/" + file.Name, Guard(context => FileAsync(context, file))).WithDisplayName("GrainWire dashboard: " + file.Name);
        }

        group.MapGet("/api/v1/overview", Guard(OverviewAsync)).WithDisplayName("GrainWire dashboard: overview");
        group.MapGet("/api/v1/rooms", Guard(RoomsAsync)).WithDisplayName("GrainWire dashboard: rooms");
        group.MapGet("/api/v1/room", Guard(RoomAsync)).WithDisplayName("GrainWire dashboard: room");
        group.MapGet("/api/v1/problems", Guard(ProblemsAsync)).WithDisplayName("GrainWire dashboard: problems");
    }

    /// <summary>Puts the headers of every response on, then answers <c>403</c> or lets <paramref name="handler"/> answer.</summary>
    private RequestDelegate Guard(RequestDelegate handler) => context =>
    {
        IHeaderDictionary headers = context.Response.Headers;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        return access.Allows(context) ? handler(context) : WriteAsync(context, s_closed);
    };

    /// <summary>The page, at its address with a trailing slash; without one, a redirect to it, under the app's path base too.</summary>
    private static Task PageAsync(HttpContext context, PageFile index)
    {
        if (context.Request.Path.Value?.EndsWith('/') != true)
        {
            context.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            context.Response.Headers.Location =
                UriHelper.BuildRelative(context.Request.PathBase, context.Request.Path.Add("/"), context.Request.QueryString);
            return Task.CompletedTask;
        }

        return FileAsync(context, index);
    }

    private static async Task FileAsync(HttpContext context, PageFile file)
    {
        // Asked again on each load, so that a page is never older than the API it reads.
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.ContentType = file.ContentType;
        context.Response.ContentLength = file.Content.Length;
        try
        {
            await context.Response.Body.WriteAsync(file.Content, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The viewer left.
        }
    }

    private Task OverviewAsync(HttpContext context) =>
        AnswerAsync(context, "overview", async cancellationToken =>
            Success(ApiModels.Overview(_clusterId, await inspector.OverviewAsync(cancellationToken).ConfigureAwait(false))));

    private Task RoomsAsync(HttpContext context)
    {
        IQueryCollection query = context.Request.Query;
        if (!TryText(query, "type", out string? type, out DashboardAnswer? invalid)
            || !TryText(query, "search", out string? search, out invalid)
            || !TryFlag(query, "attention", out bool attention, out invalid)
            || !TrySort(query, out RoomSort sort, out invalid)
            || !TryLimit(query, DefaultRooms, RoomOrder.MaxLimit, out int limit, out invalid))
        {
            return WriteAsync(context, invalid);
        }

        RoomQuery question = new(type, search, attention, sort, limit);
        return AnswerAsync(context, Key("rooms", type, search, attention ? "1" : "0", s_sorts[(int)sort], Number(limit)), async cancellationToken =>
            Success(ApiModels.Rooms(await inspector.RoomsAsync(question, cancellationToken).ConfigureAwait(false))));
    }

    /// <summary>
    /// One room, named by <c>type</c> and <c>id</c> in the query string, where every character is decoded: in a path,
    /// ASP.NET Core leaves an encoded slash as it is and decodes the rest, so two ids would read the same. A user
    /// channel's id is a player id, and can hold a slash. <c>200</c> when a silo has it, whatever silos failed before it
    /// was found; <c>404</c> when every silo answered and none has it; <c>503</c> when none of those that answered has it
    /// and a silo did not answer, or runs an older version, since it may be there; <c>400</c> without a type and an id.
    /// </summary>
    private Task RoomAsync(HttpContext context)
    {
        IQueryCollection query = context.Request.Query;
        if (!TryText(query, "type", out string? type, out DashboardAnswer? invalid)
            || !TryText(query, "id", out string? id, out invalid))
        {
            return WriteAsync(context, invalid);
        }

        if (type is null || id is null)
        {
            return WriteAsync(context, Invalid("Both type and id are needed."));
        }

        return AnswerAsync(context, Key("room", type, id), async cancellationToken =>
        {
            ClusterRoom room = await inspector.RoomAsync(type, id, cancellationToken).ConfigureAwait(false);
            if (room.Details is { } details)
            {
                return Success(ApiModels.Room(details, room.Missing, logIds.Room(new RoomAddress(type, id))));
            }

            ApiMissing missing = ApiModels.Missing(room.Missing);
            return room.Missing.Any
                ? Failure(new ApiFailure("The room was not found, and a silo did not answer: it may be there.", StatusCodes.Status503ServiceUnavailable, Missing: missing))
                : Failure(new ApiFailure("The room is not active.", StatusCodes.Status404NotFound, Missing: missing));
        });
    }

    private Task ProblemsAsync(HttpContext context)
    {
        IQueryCollection query = context.Request.Query;
        if (!TryText(query, "type", out string? type, out DashboardAnswer? invalid)
            || !TryLimit(query, DefaultProblems, RoomOrder.MaxProblems, out int limit, out invalid))
        {
            return WriteAsync(context, invalid);
        }

        return AnswerAsync(context, Key("problems", type, Number(limit)), async cancellationToken =>
            Success(ApiModels.Problems(await inspector.ProblemsAsync(type, limit, cancellationToken).ConfigureAwait(false))));
    }

    /// <summary>
    /// Answers with the answer kept for <paramref name="question"/>, or with a new one. A viewer who leaves stops waiting,
    /// and the fetch goes on for the others. A question that could not be asked, because too many are being asked at once
    /// or because it failed on this host, is answered <c>503</c>; the first failure is logged, and later ones are not, so
    /// that a page left open does not fill the log. A question the cache cancelled as the host stops is answered <c>503</c>
    /// too, and is no failure: it is not logged.
    /// </summary>
    private async Task AnswerAsync(HttpContext context, string question, Func<CancellationToken, Task<DashboardAnswer>> ask)
    {
        DashboardAnswer answer;
        try
        {
            answer = await cache.GetAsync(question, ask).WaitAsync(context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return;
        }
        catch (OperationCanceledException) when (cache.Stopping)
        {
            answer = s_stopping;
        }
        catch (AnswerCacheFullException)
        {
            answer = s_tooMany;
        }
        catch (Exception failure)
        {
            if (Interlocked.Exchange(ref _failureLogged, 1) == 0)
            {
                _log.LogWarning(failure, "A question of the GrainWire dashboard to the cluster failed, and was answered 503. Later failures are not logged.");
            }

            answer = s_failed;
        }

        await WriteAsync(context, answer).ConfigureAwait(false);
    }

    private static async Task WriteAsync(HttpContext context, DashboardAnswer answer)
    {
        HttpResponse response = context.Response;
        response.StatusCode = answer.Status;
        response.ContentType = answer.ContentType;
        response.ContentLength = answer.Body.Length;
        response.Headers.CacheControl = "no-store";
        try
        {
            await response.Body.WriteAsync(answer.Body, context.RequestAborted).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The viewer left.
        }
    }

    private static DashboardAnswer Success<T>(T body) =>
        new(StatusCodes.Status200OK, Json, JsonSerializer.SerializeToUtf8Bytes(body, ApiModels.Json));

    private static DashboardAnswer Failure(ApiFailure failure) =>
        new(failure.Status, ProblemJson, JsonSerializer.SerializeToUtf8Bytes(failure, ApiModels.Json));

    private static DashboardAnswer Invalid(string detail) =>
        Failure(new ApiFailure("The question is not valid.", StatusCodes.Status400BadRequest, detail));

    /// <summary>A text parameter: null when it is absent or empty. More than one value is not valid.</summary>
    private static bool TryText(IQueryCollection query, string name, out string? value, [NotNullWhen(false)] out DashboardAnswer? invalid)
    {
        StringValues values = query[name];
        value = null;
        invalid = null;
        if (values.Count > 1)
        {
            invalid = Invalid($"{name} is given more than once.");
            return false;
        }

        value = StringValues.IsNullOrEmpty(values) ? null : values.ToString();
        return true;
    }

    /// <summary>A flag: <c>true</c> or <c>false</c>, false when it is absent or empty.</summary>
    private static bool TryFlag(IQueryCollection query, string name, out bool value, [NotNullWhen(false)] out DashboardAnswer? invalid)
    {
        value = false;
        if (!TryText(query, name, out string? text, out invalid))
        {
            return false;
        }

        if (text is not null && !bool.TryParse(text, out value))
        {
            invalid = Invalid($"{name} must be true or false.");
            return false;
        }

        return true;
    }

    /// <summary>The order of a list of rooms, by its kebab-case name; attention when it is absent or empty.</summary>
    private static bool TrySort(IQueryCollection query, out RoomSort sort, [NotNullWhen(false)] out DashboardAnswer? invalid)
    {
        sort = RoomSort.Attention;
        if (!TryText(query, "sort", out string? text, out invalid))
        {
            return false;
        }

        if (text is not null)
        {
            int index = Array.IndexOf(s_sorts, text);
            if (index < 0)
            {
                invalid = Invalid("sort must be one of " + string.Join(", ", s_sorts) + ".");
                return false;
            }

            sort = (RoomSort)index;
        }

        return true;
    }

    /// <summary>The most a list returns: a whole number from 1 to <paramref name="max"/>; <paramref name="fallback"/> when it is absent or empty.</summary>
    private static bool TryLimit(IQueryCollection query, int fallback, int max, out int limit, [NotNullWhen(false)] out DashboardAnswer? invalid)
    {
        limit = fallback;
        if (!TryText(query, "limit", out string? text, out invalid))
        {
            return false;
        }

        if (text is not null && (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > max))
        {
            invalid = Invalid($"limit must be a whole number from 1 to {Number(max)}.");
            return false;
        }

        return true;
    }

    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A question's key: each part with its length before it, so that no two questions have the same key.</summary>
    private static string Key(string kind, params ReadOnlySpan<string?> parts)
    {
        StringBuilder key = new(kind);
        foreach (string? part in parts)
        {
            key.Append('|');
            if (part is null)
            {
                key.Append('-');
            }
            else
            {
                key.Append(part.Length).Append(':').Append(part);
            }
        }

        return key.ToString();
    }

    /// <summary>An answer of the API, made once and written to every viewer of its question.</summary>
    /// <param name="Status">The status code.</param>
    /// <param name="ContentType">The content type: JSON, or a problem in JSON.</param>
    /// <param name="Body">The JSON.</param>
    private sealed record DashboardAnswer(int Status, string ContentType, byte[] Body);
}
