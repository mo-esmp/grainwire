using System.Globalization;
using System.Net.Http.Json;
using DeliverySample.Contracts;
using GrainWire.Client;

namespace DeliverySample.Simulator;

/// <summary>What every simulated person has: the server's address, and what they can ask it.</summary>
public sealed class Phone(HttpClient http, Uri gateway)
{
    /// <summary>The server's HTTP side.</summary>
    public HttpClient Http { get; } = http;

    /// <summary>Connects to the gateway as <paramref name="name"/>, as an app on a phone does.</summary>
    public Task<GrainWireClient> ConnectAsync(string name, Action<UserChannel>? onUserChannel, CancellationToken cancellationToken) =>
        GrainWireClient.ConnectAsync(
            new GrainWireClientOptions { Url = gateway, Username = name, OnUserChannel = onUserChannel }, cancellationToken);

    /// <summary>
    /// Whether a request failed because of the connection or the server, and not because of what it asked: it can be sent
    /// again.
    /// </summary>
    public static bool IsBadConnection(Exception error, CancellationToken cancellationToken) =>
        error is HttpRequestException || (error is TaskCanceledException && !cancellationToken.IsCancellationRequested);

    /// <summary>The way between two places, or null when there is none.</summary>
    /// <exception cref="HttpRequestException">The server could not be reached, or could not answer.</exception>
    public async Task<StreetRoute?> RouteAsync(GeoPoint from, GeoPoint to, GeoPoint? closed, CancellationToken cancellationToken)
    {
        string url = $"/api/route?from={Text(from)}&to={Text(to)}" + (closed is null ? "" : $"&closed={Text(closed)}");
        using HttpResponseMessage response = await Http.GetAsync(url, cancellationToken);
        if ((int)response.StatusCode is >= 400 and < 500)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<StreetRoute>(cancellationToken);
    }

    private static string Text(GeoPoint point) => string.Create(CultureInfo.InvariantCulture, $"{point.Lat:0.######},{point.Lng:0.######}");
}
