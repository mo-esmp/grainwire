using GrainWire.Dashboard;
using GrainWire.Internal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;

namespace GrainWire.Tests.Support;

/// <summary>
/// An ASP.NET Core app with the dashboard on a port of its own, in an environment the test names, asking fake silos
/// instead of a cluster of cluster id "games". It keeps what the dashboard logs.
/// </summary>
internal sealed class DashboardHost : IAsyncDisposable
{
    private DashboardHost(WebApplication app, HttpClient client, LogCapture log)
    {
        App = app;
        Client = client;
        Log = log;
    }

    public WebApplication App { get; }

    /// <summary>A client of the app that does not follow redirects, with a bounded wait for each request.</summary>
    public HttpClient Client { get; }

    /// <summary>What was logged in the category <c>GrainWire.Dashboard</c>.</summary>
    public LogCapture Log { get; }

    /// <summary>Starts the app.</summary>
    /// <param name="environment">The host's environment.</param>
    /// <param name="silos">The silos the dashboard asks.</param>
    /// <param name="options">Sets the dashboard's options.</param>
    /// <param name="services">Adds services: authentication and authorization, for example.</param>
    /// <param name="map">Maps the dashboard, and anything else; <c>MapGrainWireDashboard()</c> by default.</param>
    public static async Task<DashboardHost> StartAsync(string environment, IClusterSilos silos, Action<GrainWireDashboardOptions>? options = null,
        Action<IServiceCollection>? services = null, Action<WebApplication>? map = null)
    {
        int port = Ports.Next();
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Error);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        LogCapture log = new("GrainWire.Dashboard");
        log.AddTo(builder.Services);
        builder.Services.AddSingleton(silos);
        builder.Services.Configure<ClusterOptions>(cluster => cluster.ClusterId = "games");
        builder.Services.AddGrainWireDashboard(options);
        services?.Invoke(builder.Services);
        WebApplication app = builder.Build();
        (map ?? (static app => app.MapGrainWireDashboard()))(app);
        await app.StartAsync();
        HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(15),
        };
        return new DashboardHost(app, client, log);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        using CancellationTokenSource stopping = new(TimeSpan.FromSeconds(20));
        try
        {
            await App.StopAsync(stopping.Token);
        }
        catch (OperationCanceledException)
        {
            // Stopping timed out: nothing more to do in a test.
        }

        await App.DisposeAsync();
    }
}
