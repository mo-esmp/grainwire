using GrainWire.Dashboard.Internal;
using GrainWire.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace GrainWire.Dashboard;

/// <summary>Adds the GrainWire dashboard, a live page of a cluster's active rooms and its HTTP API, to an ASP.NET Core host.</summary>
public static class GrainWireDashboardExtensions
{
    /// <summary>
    /// Adds what the dashboard needs. Works in a host that runs an Orleans silo (<c>UseOrleans</c>) and in one that is
    /// only an Orleans client of the cluster (<c>UseOrleansClient</c>); the silos need nothing beyond <c>AddGrainWire</c>.
    /// Call <see cref="MapGrainWireDashboard"/> on the built app.
    /// </summary>
    /// <param name="services">The host's services.</param>
    /// <param name="configure">Sets the options; by default the page is closed outside Development without an authorization requirement.</param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is null.</exception>
    public static IServiceCollection AddGrainWireDashboard(this IServiceCollection services, Action<GrainWireDashboardOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        OptionsBuilder<GrainWireDashboardOptions> options = services.AddOptions<GrainWireDashboardOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        services.TryAddSingleton<IClusterSilos, ClusterSilos>();
        services.TryAddSingleton(static provider => new ClusterInspector(provider.GetRequiredService<IClusterSilos>())
        {
            Time = provider.GetService<TimeProvider>() ?? TimeProvider.System,
        });
        services.TryAddSingleton(static provider => new AnswerCache(provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.TryAddSingleton<DashboardAccess>();
        LogIds.Register(services);
        services.TryAddSingleton<DashboardApi>();
        return services;
    }

    /// <summary>
    /// Maps the page and its API under <paramref name="path"/>: the page at <c>{path}/</c> (a request without the
    /// trailing slash is redirected to it) and the API at <c>{path}/api/v1/</c>, <c>GET</c> only. Every endpoint is
    /// closed outside the Development environment unless it carries an authorization requirement, which the returned
    /// builder adds to all of them (<c>RequireAuthorization("staff")</c>), or
    /// <see cref="GrainWireDashboardOptions.AllowAnonymousAccess"/> is set. An <c>AllowAnonymous</c> on the endpoints, or
    /// on a group around them, leaves them closed; a fallback policy of the app's is no requirement on them.
    /// </summary>
    /// <param name="endpoints">The app, or a route group of it.</param>
    /// <param name="path">Where the page is, beginning with a slash; <c>/grainwire</c> by default.</param>
    /// <returns>A builder of conventions for every endpoint of the dashboard.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="endpoints"/> or <paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="path"/> does not begin with a slash.</exception>
    /// <exception cref="InvalidOperationException"><see cref="AddGrainWireDashboard"/> was not called on the host's services.</exception>
    public static IEndpointConventionBuilder MapGrainWireDashboard(this IEndpointRouteBuilder endpoints, string path = "/grainwire")
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(path);
        if (!path.StartsWith('/'))
        {
            throw new ArgumentException("The dashboard's path must begin with a slash, as in \"/grainwire\".", nameof(path));
        }

        DashboardApi api = endpoints.ServiceProvider.GetService<DashboardApi>()
            ?? throw new InvalidOperationException("Call services.AddGrainWireDashboard() before MapGrainWireDashboard().");
        RouteGroupBuilder group = endpoints.MapGroup(path);
        api.Map(group);
        return group;
    }
}
