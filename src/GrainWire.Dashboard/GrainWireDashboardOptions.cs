namespace GrainWire.Dashboard;

/// <summary>The options of the GrainWire dashboard, set with <see cref="GrainWireDashboardExtensions.AddGrainWireDashboard"/>.</summary>
public sealed class GrainWireDashboardOptions
{
    /// <summary>
    /// Whether the page and its API answer a request outside the Development environment when their endpoints carry no
    /// authorization requirement. False by default: then such a request is answered <c>403</c>, and a warning says how
    /// to fix it. Set it only when the page is protected in another way, such as a private port or a proxy that
    /// authenticates; otherwise add a requirement with <c>MapGrainWireDashboard(...).RequireAuthorization(...)</c>.
    /// The page shows every room's state, members and errors, unless a room hides them.
    /// </summary>
    public bool AllowAnonymousAccess { get; set; }
}
