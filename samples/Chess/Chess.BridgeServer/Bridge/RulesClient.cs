using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ChessBridge.Server.Bridge;

/// <summary>
/// Calls the external rules service over HTTP. The base address, the timeout and the connection pool are set where it
/// is registered (Program.cs).
/// </summary>
public sealed class RulesClient(HttpClient http)
{
    /// <summary>
    /// Sends one room operation to the rules service and returns its decision.
    /// </summary>
    /// <param name="request">The room's state and what happened.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The decision, as sent.</returns>
    /// <exception cref="RulesServiceException">The service answered with an error or an empty body.</exception>
    /// <exception cref="HttpRequestException">The service could not be reached.</exception>
    /// <exception cref="OperationCanceledException">
    /// The service did not answer, body included, within the client's timeout, or <paramref name="cancellationToken"/> was cancelled.
    /// </exception>
    public async Task<RulesDecision> DecideAsync(RulesRequest request, CancellationToken cancellationToken = default)
    {
        // One deadline for the whole exchange. The response body is read as a stream (ResponseHeadersRead), which
        // HttpClient.Timeout does not cover, so the same timeout is applied to the body read here.
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(http.Timeout);

        // A sized body, not PostAsJsonAsync's chunked stream: simple HTTP servers (Python's http.server among them)
        // only read bodies that have a Content-Length.
        using ByteArrayContent content = new(JsonSerializer.SerializeToUtf8Bytes(request, RulesJson.Options));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using HttpRequestMessage message = new(HttpMethod.Post, "decide") { Content = content };
        using HttpResponseMessage response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(deadline.Token);
            throw new RulesServiceException($"The rules service answered {(int)response.StatusCode}: {body}");
        }

        // Parsed straight from the stream: no second, buffered copy of a decision that may carry many views.
        return await response.Content.ReadFromJsonAsync<RulesDecision>(RulesJson.Options, deadline.Token)
            ?? throw new RulesServiceException("The rules service answered with an empty body.");
    }
}

/// <summary>
/// The rules service failed. The room operation is undone and the player gets an error.
/// </summary>
public sealed class RulesServiceException(string message) : Exception(message);
