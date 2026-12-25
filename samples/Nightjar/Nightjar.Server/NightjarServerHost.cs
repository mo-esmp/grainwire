using GrainWire;
using GrainWire.Server;

namespace NightjarSample.Server;

/// <summary>
/// Builds the game's server: an Orleans silo with a room for each heist, the GrainWire gateway, and the page.
/// </summary>
public static class NightjarServerHost
{
    /// <summary>
    /// Builds the app. <paramref name="configure"/> runs first, before any setting is read, so a test can change the
    /// configuration. Every setting has a default.
    /// </summary>
    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        configure?.Invoke(builder);

        IConfiguration config = builder.Configuration;
        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: config.GetValue("Orleans:SiloPort", 11115),
                gatewayPort: config.GetValue("Orleans:GatewayPort", 30004));

            // No storage provider: a heist lasts minutes, and it ends with its players or with the server.
            silo.AddGrainWire(gw => gw.ConfigureRoom("nightjar", room =>
            {
                room.MaxMembers = 2;

                // How long the heist waits, paused, for a player whose connection is gone.
                room.GracePeriod = TimeSpan.FromSeconds(config.GetValue("Nightjar:GraceSeconds", 60));
            }));
        });

        // Before the gateway, which otherwise brings its own for development, where a player is who they say they are.
        builder.Services.AddSingleton<IConnectionAuthenticator, SeatAuthenticator>();
        builder.Services.AddGrainWireGateway();

        WebApplication app = builder.Build();

        // There is no dashboard here, as the other samples have in Development: it shows a room's whole state, and so
        // the codes to whoever opens it.
        app.UseDefaultFiles();
        // A browser asks each time whether its copy is still the newest: an old page and a new server do not understand
        // each other. Without this header it may use the copy without asking.
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache",
        });
        app.MapGrainWire();
        if (!app.Environment.WebRootFileProvider.GetFileInfo("index.html").Exists)
        {
            // A fresh clone has no page yet, and an empty browser window does not say so.
            app.Logger.LogWarning("{Help}", NoPage);
            app.MapGet("/", () => Results.Text(NoPage, statusCode: StatusCodes.Status503ServiceUnavailable));
        }

        return app;
    }

    private const string NoPage = """
        The page of the heist has not been built yet. Stop the server, run these two lines in the repository's root
        (they need Node.js), and start it again:

          (cd clients/ts && npm ci && npm run build)
          (cd samples/Nightjar/Nightjar.WebClient && npm ci && npm run build)

        """;
}
