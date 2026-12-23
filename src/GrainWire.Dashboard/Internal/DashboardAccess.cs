using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrainWire.Dashboard.Internal;

/// <summary>
/// Who may use the dashboard (design 6.7): closed by default. A request passes when the host is in the Development
/// environment, when <see cref="GrainWireDashboardOptions.AllowAnonymousAccess"/> is set, or when its endpoint carries an
/// authorization requirement (<see cref="IAuthorizeData"/>) and nothing that lets anyone in. The app's authorization
/// middleware has enforced that requirement before the endpoint runs. It is decided for each request, from the endpoint's
/// metadata as it is then, since conventions can be added after the endpoints are mapped.
/// </summary>
/// <param name="environment">The host's environment.</param>
/// <param name="options">The dashboard's options.</param>
/// <param name="loggers">Makes the logger of the category <c>GrainWire.Dashboard</c>.</param>
internal sealed class DashboardAccess(IHostEnvironment environment, IOptions<GrainWireDashboardOptions> options, ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("GrainWire.Dashboard");
    private int _warned;

    /// <summary>
    /// Whether the request may be answered. The first request refused logs a warning that says how to open the page;
    /// later ones log nothing, so that a page left open does not fill the log.
    /// </summary>
    /// <param name="context">The request, routed to one of the dashboard's endpoints.</param>
    /// <returns>True when the request may be answered; false when it is to be answered <c>403</c>.</returns>
    public bool Allows(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (environment.IsDevelopment() || options.Value.AllowAnonymousAccess || HasRequirement(context.GetEndpoint()?.Metadata))
        {
            return true;
        }

        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            _log.LogWarning(
                "The GrainWire dashboard refused a request: outside the Development environment its endpoints need an authorization requirement. " +
                "Add one with MapGrainWireDashboard(...).RequireAuthorization(\"policy\"), or set GrainWireDashboardOptions.AllowAnonymousAccess " +
                "when the page is protected in another way, such as a private port or a proxy that authenticates. " +
                "An AllowAnonymous on the endpoints or a group around them, and an app's fallback policy, do not open it.");
        }

        return false;
    }

    /// <summary>
    /// Whether the endpoint carries an authorization requirement: <see cref="IAuthorizeData"/>, as <c>[Authorize]</c> and
    /// every <c>RequireAuthorization</c> add, and no <see cref="IAllowAnonymous"/>, which makes the middleware let anyone
    /// in. Only <see cref="IAuthorizeData"/> counts: every version of ASP.NET Core refuses to run an endpoint that has it
    /// when no authorization middleware ran. ASP.NET Core 10 runs one with only a policy or the data of a requirement, so
    /// an app without that middleware would let anyone through; ASP.NET Core 11 refuses those as well.
    /// </summary>
    private static bool HasRequirement(EndpointMetadataCollection? metadata) =>
        metadata is not null
        && metadata.GetMetadata<IAllowAnonymous>() is null
        && metadata.GetMetadata<IAuthorizeData>() is not null;
}
