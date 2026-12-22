using FeedSample.Server.Feeds;
using GrainWire;
using GrainWire.Dashboard;
using GrainWire.Server;

namespace FeedSample.Server;

/// <summary>
/// Builds the feed server: an Orleans silo whose feeds keep their notices, the GrainWire gateway, the browser client
/// and, in Development, the announcements endpoint and the dashboard.
/// </summary>
public static class FeedServerHost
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
                siloPort: config.GetValue("Orleans:SiloPort", 11113),
                gatewayPort: config.GetValue("Orleans:GatewayPort", 30002));

            // A feed with a storage provider outlives the people in it: when the last reader leaves, the feed and the
            // notices it keeps stay in storage, and an announcement can still be posted to it. Without one, a feed and
            // its history would end with its last reader. The memory provider keeps them until the server stops; a
            // real app names a durable provider here (ADO.NET, Redis, Azure, ...) and nothing else changes.
            const string storageName = "feeds";
            silo.AddMemoryGrainStorage(storageName);

            silo.AddGrainWire(gw => gw.ConfigureRoom("feed", room =>
            {
                room.StorageProvider = storageName;

                // A reader whose connection is gone is removed after this. When their client comes back it joins
                // again and is caught up with what was kept meanwhile, so a long absence needs no long grace period.
                room.GracePeriod = TimeSpan.FromSeconds(config.GetValue("Feed:GraceSeconds", 30));

                // What a feed keeps. Each limit is checked when a notice is kept, and the oldest notices go first. The
                // newest 500 at most, none older than 30 days. With storage, the newest 64 notices (or 16 KiB) are
                // saved in the room's record with every post, and older ones in blocks of their own that are read
                // only when someone pages back to them.
                room.History.MaxEvents = config.GetValue("Feed:MaxEvents", 500);
                room.History.MaxAge = TimeSpan.FromDays(config.GetValue("Feed:MaxAgeDays", 30));
            }));
        });

        // The client opens a feed that does not exist yet by creating it, so allow more than the default 10 a minute.
        builder.Services.AddGrainWireGateway(o => o.RoomCreationsPerMinute = 60);

        // The live view of the open feeds, at /grainwire. Only in Development: it has no sign-in here, and shows every
        // feed's state and readers. An app that keeps it in Production maps it with RequireAuthorization(...).
        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddGrainWireDashboard();
        }

        WebApplication app = builder.Build();

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGrainWire();
        if (app.Environment.IsDevelopment())
        {
            app.MapGrainWireDashboard();

            // Anyone who can reach it can post as any author, so it is mapped only in Development. A real app puts it
            // behind the sign-in of the systems that announce.
            app.MapAnnouncements();
        }

        return app;
    }
}
