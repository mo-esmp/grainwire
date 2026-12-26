using DeliverySample.Contracts;
using GrainWire;
using GrainWire.Protocol;
using Microsoft.Extensions.Primitives;

namespace DeliverySample.Server.Orders;

/// <summary>
/// How a shop's till talks to an order: plain HTTP calls, since a till is an existing system that speaks nothing else.
/// Each one becomes a command to the order's room with <see cref="IRoomCommands"/>, handled by the same code as the
/// buttons on the shop's screen.
/// </summary>
public static class TillEndpoints
{
    /// <summary>What every command id of these endpoints starts with, so it never meets one that other server code sends.</summary>
    private const string CommandIdPrefix = "till:";

    private const int MaxKeyLength = 64;

    /// <summary>
    /// Maps <c>POST /api/orders/{id}/accept</c> with <c>{"minutes": 8}</c>, <c>POST /api/orders/{id}/ready</c> without a
    /// body, and <c>POST /api/orders/{id}/cancel</c> with <c>{"reason": "..."}</c>. An <c>Idempotency-Key</c> header makes
    /// a retry safe: the room remembers the key and answers the retry like the first call, without doing it again.
    /// </summary>
    /// <returns>
    /// 204; 400 for what is not valid; 404 for an order that does not exist; 409 when the order is past that step; 503
    /// when the room could not answer. A 503 with the code <c>outcome-unknown</c> may have done it.
    /// </returns>
    public static IEndpointRouteBuilder MapTill(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/orders/{id}/accept", (string id, AcceptRequest? body, HttpRequest http, IRoomCommands rooms, CancellationToken ct) =>
            SendAsync(id, "accept", body ?? new AcceptRequest(0), http, rooms, ct));
        app.MapPost("/api/orders/{id}/ready", (string id, HttpRequest http, IRoomCommands rooms, CancellationToken ct) =>
            SendAsync(id, "ready", null, http, rooms, ct));
        app.MapPost("/api/orders/{id}/cancel", (string id, CancelRequest? body, HttpRequest http, IRoomCommands rooms, CancellationToken ct) =>
            SendAsync(id, "cancel", body ?? new CancelRequest(null), http, rooms, ct));
        return app;
    }

    private static async Task<IResult> SendAsync(
        string id, string command, object? data, HttpRequest http, IRoomCommands rooms, CancellationToken cancellationToken)
    {
        if (!RoomAddress.IsValidSegment(id))
        {
            return Problem(StatusCodes.Status400BadRequest, "invalid-order", "An order id is 1 to 128 characters of A-Z, a-z, 0-9, _, ., ~ and -.");
        }

        string? key = null;
        if (http.Headers.TryGetValue("Idempotency-Key", out StringValues values))
        {
            key = values.Count == 1 ? values[0] : null;
            if (string.IsNullOrEmpty(key) || key.Length > MaxKeyLength || key.Any(c => c is < '!' or > '~'))
            {
                return Problem(StatusCodes.Status400BadRequest, "invalid-key", "An Idempotency-Key is 1 to 64 visible ASCII characters, sent once.");
            }
        }

        RoomCommandResult result;
        try
        {
            result = await rooms.SendAsync(
                new RoomAddress("order", id), command, data,
                commandId: key is null ? null : CommandIdPrefix + key, cancellationToken: cancellationToken);
        }
        catch (TimeoutException)
        {
            return Problem(
                StatusCodes.Status503ServiceUnavailable,
                "outcome-unknown",
                key is null
                    ? "The order did not answer in time, and it may have done it. Look at the order before you send it again; send an Idempotency-Key to make a retry safe."
                    : "The order did not answer in time, and it may have done it. Send it again with the same Idempotency-Key: it is done once.");
        }

        return result switch
        {
            { Status: ReplyStatus.Ok } => Results.NoContent(),
            { Code: Wire.Codes.RoomNotFound } => Problem(StatusCodes.Status404NotFound, result.Code, "There is no order with this id."),
            { Code: "wrong-status" or "too-late" } => Problem(StatusCodes.Status409Conflict, result.Code, result.Reason),
            { Status: ReplyStatus.Rejected } => Problem(StatusCodes.Status400BadRequest, result.Code, result.Reason),
            _ => Problem(StatusCodes.Status503ServiceUnavailable, result.Code, result.Reason),
        };
    }

    private static IResult Problem(int status, string? code, string? detail) =>
        Results.Problem(detail: detail, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = code });
}
