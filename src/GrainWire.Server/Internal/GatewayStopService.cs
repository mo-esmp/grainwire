using Microsoft.Extensions.Hosting;

namespace GrainWire.Server.Internal;

/// <summary>
/// Bounds the gateway's stop. The host stops MqttWire's server first, which closes every connection and tells the
/// gateway about each; this service's <see cref="StopAsync"/> comes after that, stops the timer that closes
/// connections whose token expires, and gives the requests that were already accepted <see cref="RequestGrace"/> in
/// total to finish.
/// </summary>
internal sealed class GatewayStopService(Gateway gateway) : IHostedService
{
    /// <summary>How long accepted requests may take to finish, in total, once the gateway stops.</summary>
    internal static readonly TimeSpan RequestGrace = TimeSpan.FromSeconds(5);

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        gateway.StopExpiries();
        return gateway.WaitForRequestsAsync(RequestGrace, cancellationToken);
    }
}
