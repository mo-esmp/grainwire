using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using GrainWire.Dashboard;
using GrainWire.Dashboard.Internal;
using GrainWire.Internal;
using GrainWire.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GrainWire.Tests;

/// <summary>Who may use the dashboard (design 6.7): it is closed outside Development without an authorization requirement.</summary>
public sealed class DashboardAccessTests
{
    /// <summary>Every path of a dashboard mapped at <c>{prefix}/grainwire</c>, and what it answers when it is open.</summary>
    internal static IReadOnlyList<(string Path, HttpStatusCode Open)> Paths(string prefix = "") =>
    [
        (prefix + "/grainwire", HttpStatusCode.MovedPermanently),
        (prefix + "/grainwire/", HttpStatusCode.OK),
        .. PageFiles.Embedded.Files.Select(file => (prefix + "/grainwire/" + file.Name, HttpStatusCode.OK)),
        (prefix + "/grainwire/api/v1/overview", HttpStatusCode.OK),
        (prefix + "/grainwire/api/v1/rooms", HttpStatusCode.OK),
        (prefix + "/grainwire/api/v1/room?type=chess&id=game", HttpStatusCode.OK),
        (prefix + "/grainwire/api/v1/problems", HttpStatusCode.OK),
    ];

    /// <summary>One silo with the room chess/game, which answers every path.</summary>
    internal static (FakeSilos Silos, FakeInspector Inspector) OneRoom()
    {
        FakeSilos silos = new();
        FakeInspector inspector = silos.Add(1);
        RoomRow row = new() { Type = "chess", Id = "game", Silo = inspector.Silo, ActiveSince = FakeSilos.Start };
        inspector.Rows = [row];
        inspector.Matched = 1;
        inspector.Details = new RoomDetails { Room = row, Outcome = LookOutcome.Ok, State = "{}"u8.ToArray(), StateBytes = 2 };
        return (silos, inspector);
    }

    [Fact]
    public async Task Outside_Development_the_page_and_the_API_answer_403_without_an_authorization_requirement()
    {
        (FakeSilos silos, FakeInspector inspector) = OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Production, silos);

        foreach ((string path, _) in Paths())
        {
            using HttpResponseMessage response = await host.Client.GetAsync(path);
            Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{path} answered {response.StatusCode}.");
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(DashboardApi.ContentSecurityPolicy, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        }

        // Nothing was asked of the cluster, and the log says once how to open the page.
        Assert.Equal(0, inspector.Calls);
        LogEntry warning = Assert.Single(host.Log.Entries());
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("RequireAuthorization", warning.Message, StringComparison.Ordinal);
        Assert.Contains("AllowAnonymousAccess", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task In_Development_they_are_open()
    {
        (FakeSilos silos, _) = OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Development, silos);

        await AssertOpenAsync(host.Client, Paths());
        Assert.Empty(host.Log.Entries());
    }

    [Fact]
    public async Task With_AllowAnonymousAccess_they_are_open()
    {
        (FakeSilos silos, _) = OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Production, silos, options => options.AllowAnonymousAccess = true);

        await AssertOpenAsync(host.Client, Paths());
        Assert.Empty(host.Log.Entries());
    }

    [Fact]
    public async Task A_requirement_is_enforced_by_the_app()
    {
        (FakeSilos silos, FakeInspector inspector) = OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Production, silos, services: StaffOnly,
            map: static app => app.MapGrainWireDashboard().RequireAuthorization("staff"));

        foreach ((string path, HttpStatusCode open) in Paths())
        {
            // No one: the app's scheme challenges. Someone who is not staff: the app forbids. Staff: the page is open.
            Assert.Equal((path, HttpStatusCode.Unauthorized), (path, await StatusAsync(host.Client, path, role: null)));
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, await StatusAsync(host.Client, path, role: "guest")));
            Assert.Equal((path, open), (path, await StatusAsync(host.Client, path, role: "staff")));
        }

        // The 403 was the app's: the dashboard refused nothing.
        Assert.Empty(host.Log.Entries());
        Assert.True(inspector.Calls > 0);
    }

    [Fact]
    public async Task AllowAnonymous_on_a_group_around_the_page_leaves_it_closed()
    {
        (FakeSilos silos, FakeInspector inspector) = OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Production, silos, services: StaffOnly, map: static app =>
        {
            app.MapGroup("/open").AllowAnonymous().MapGrainWireDashboard();

            // A requirement under a group that lets anyone in: the app's middleware lets everyone through, so it is none.
            app.MapGroup("/voided").AllowAnonymous().MapGrainWireDashboard().RequireAuthorization("staff");
        });

        foreach ((string path, _) in Paths("/open").Concat(Paths("/voided")))
        {
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, await StatusAsync(host.Client, path, role: null)));
            Assert.Equal((path, HttpStatusCode.Forbidden), (path, await StatusAsync(host.Client, path, role: "staff")));
        }

        Assert.Equal(0, inspector.Calls);
        Assert.Single(host.Log.Entries());
    }

    /// <summary>
    /// ASP.NET Core 10 refuses an endpoint with <c>[Authorize]</c> data when the app has no authorization middleware, but
    /// not one with a raw policy or the data of a requirement: in such an app those would let anyone in, so they open
    /// nothing. ASP.NET Core 11 refuses all three itself, with an exception, before the dashboard is asked.
    /// </summary>
    [Fact]
    public async Task A_policy_or_the_data_of_a_requirement_alone_leaves_it_closed()
    {
        (FakeSilos silos, FakeInspector inspector) = OneRoom();
        await using DashboardHost host = await DashboardHost.StartAsync(Environments.Production, silos, map: static app =>
        {
            app.MapGroup("/policy").MapGrainWireDashboard().WithMetadata(new AuthorizationPolicyBuilder().RequireRole("staff").Build());
            app.MapGroup("/data").MapGrainWireDashboard().WithMetadata(new StaffRequirement());
        });
#if NET11_0_OR_GREATER
        const HttpStatusCode Refused = HttpStatusCode.InternalServerError;
#else
        const HttpStatusCode Refused = HttpStatusCode.Forbidden;
#endif

        foreach ((string path, _) in Paths("/policy").Concat(Paths("/data")))
        {
            Assert.Equal((path, Refused), (path, await StatusAsync(host.Client, path, role: null)));
        }

        Assert.Equal(0, inspector.Calls);
    }

    private static async Task AssertOpenAsync(HttpClient client, IReadOnlyList<(string Path, HttpStatusCode Open)> paths)
    {
        foreach ((string path, HttpStatusCode open) in paths)
        {
            Assert.Equal((path, open), (path, await StatusAsync(client, path, role: null)));
        }
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path, string? role)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        if (role is not null)
        {
            request.Headers.Add(HeaderScheme.Header, role);
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>The app's own authentication, by a header that names the user's role, and a policy "staff".</summary>
    private static void StaffOnly(IServiceCollection services)
    {
        services.AddAuthentication(HeaderScheme.Name).AddScheme<AuthenticationSchemeOptions, HeaderScheme>(HeaderScheme.Name, null);
        services.AddAuthorizationBuilder().AddPolicy("staff", policy => policy.RequireRole("staff"));
    }

    /// <summary>The data of a requirement, as an attribute that implements it would give.</summary>
    private sealed class StaffRequirement : IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() => [new RolesAuthorizationRequirement(["staff"])];
    }

    /// <summary>Signs in whoever sends the header, in the role it names; nobody without it.</summary>
    private sealed class HeaderScheme(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string Name = "Header";
        public const string Header = "X-Test-Role";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(Header, out Microsoft.Extensions.Primitives.StringValues role))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            ClaimsIdentity identity = new([new Claim(ClaimTypes.Name, "someone"), new Claim(ClaimTypes.Role, role.ToString())], Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Name)));
        }
    }
}
