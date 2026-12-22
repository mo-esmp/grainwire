using FeedSample.Contracts;
using GrainWire;
using GrainWire.Protocol;

namespace FeedSample.Server.Feeds;

/// <summary>
/// The announcements endpoint: how another system (a build, a deploy, an alert) posts to a feed. It sends the feed's
/// room the <c>announce</c> command with <see cref="IRoomCommands"/>, so the notice is kept like a member's, also when
/// nobody has the feed open.
/// </summary>
public static class AnnouncementEndpoints
{
    /// <summary>What every command id of this endpoint starts with, so it never meets one that other server code sends.</summary>
    private const string CommandIdPrefix = "announce:";

    /// <summary>
    /// Maps <c>POST /api/feeds/{id}/announcements</c>. The body is <c>{"author": "...", "text": "..."}</c>. An
    /// <c>Idempotency-Key</c> header makes a retry safe: the room remembers the key of a notice it posted and answers a
    /// retry with the same notice, without posting it again.
    /// </summary>
    /// <returns>
    /// 200 with the notice; 400 for a feed id, key, author or text that is not valid; 404 when the feed does not exist
    /// (an announcement never creates one); 503 when the room could not answer. A 503 with the code
    /// <c>outcome-unknown</c> may have posted the notice: a call with a key is sent again with the same key, and a call
    /// without one is sent again only once the feed shows that it was not posted.
    /// </returns>
    public static IEndpointRouteBuilder MapAnnouncements(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/feeds/{id}/announcements", AnnounceAsync);
        return app;
    }

    private static async Task<IResult> AnnounceAsync(
        string id, AnnounceRequest? body, HttpRequest http, IRoomCommands rooms, CancellationToken cancellationToken)
    {
        if (!RoomAddress.IsValidSegment(id))
        {
            return Problem(StatusCodes.Status400BadRequest, "invalid-feed", "A feed id is 1 to 128 characters of A-Z, a-z, 0-9, _, ., ~ and -.");
        }

        string? key = null;
        if (http.Headers.TryGetValue("Idempotency-Key", out Microsoft.Extensions.Primitives.StringValues values))
        {
            key = values.Count == 1 ? values[0] : null;
            if (!FeedRules.IsValidIdempotencyKey(key))
            {
                return Problem(StatusCodes.Status400BadRequest, "invalid-key", "An Idempotency-Key is 1 to 64 visible ASCII characters, sent once.");
            }
        }

        // The author and the text are the room's to check: it is the authority, and answers with the same codes as
        // for a member's post.
        RoomCommandResult result;
        try
        {
            result = await rooms.SendAsync(
                new RoomAddress("feed", id), "announce", body ?? new AnnounceRequest(null, null),
                commandId: key is null ? null : CommandIdPrefix + key, cancellationToken: cancellationToken);
        }
        catch (TimeoutException)
        {
            // Only a key makes sending it again safe: without one, a notice that was posted before the timeout would be
            // posted twice, and so it would with a key added now.
            return Problem(
                StatusCodes.Status503ServiceUnavailable,
                "outcome-unknown",
                key is null
                    ? "The feed did not answer in time, and it may have posted the notice. Check the feed before you send it again; send an Idempotency-Key to make a retry safe."
                    : "The feed did not answer in time, and it may have posted the notice. Send it again with the same Idempotency-Key: it is posted once.");
        }

        return result switch
        {
            { Status: ReplyStatus.Ok } => Results.Ok(result.Data.As<Notice>()),
            { Code: Wire.Codes.RoomNotFound } => Problem(StatusCodes.Status404NotFound, result.Code, "There is no feed with this id. Open it in the client to create it."),
            { Status: ReplyStatus.Rejected } => Problem(StatusCodes.Status400BadRequest, result.Code, result.Reason),
            _ => Problem(StatusCodes.Status503ServiceUnavailable, result.Code, result.Reason),
        };
    }

    private static IResult Problem(int status, string? code, string? detail) =>
        Results.Problem(detail: detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code });
}
