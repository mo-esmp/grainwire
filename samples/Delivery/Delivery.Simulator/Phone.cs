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

    /// <summary>The way between two places, or null when there is none.</summary>
    public async Task<StreetRoute?> RouteAsync(GeoPoint from, GeoPoint to, GeoPoint? closed, CancellationToken cancellationToken)
    {
        string url = $"/api/route?from={Text(from)}&to={Text(to)}" + (closed is null ? "" : $"&closed={Text(closed)}");
        using HttpResponseMessage response = await Http.GetAsync(url, cancellationToken);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<StreetRoute>(cancellationToken) : null;
    }

    private static string Text(GeoPoint point) => string.Create(CultureInfo.InvariantCulture, $"{point.Lat:0.######},{point.Lng:0.######}");
}
