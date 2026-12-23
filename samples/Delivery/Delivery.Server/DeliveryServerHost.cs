using DeliverySample.Server.Orders;
using DeliverySample.Server.Streets;
using DeliverySample.Simulator;
using GrainWire;
using GrainWire.Dashboard;
using GrainWire.Server;

namespace DeliverySample.Server;

/// <summary>
/// Builds the delivery server: an Orleans silo with a room for each order and one for the city, the GrainWire gateway,
/// the browser client and, in Development, the shops' till endpoints, the dashboard and the simulated city.
/// </summary>
public static class DeliveryServerHost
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
        DeliveryOptions options = config.GetSection("Delivery").Get<DeliveryOptions>() ?? new DeliveryOptions();
        builder.Services.Configure<DeliveryOptions>(config.GetSection("Delivery"));
        builder.Services.AddSingleton(_ => StreetMap.Load());

        builder.UseOrleans(silo =>
        {
            silo.UseLocalhostClustering(
                siloPort: config.GetValue("Orleans:SiloPort", 11113),
                gatewayPort: config.GetValue("Orleans:GatewayPort", 30002));

            // An order with a storage provider is there when everyone's phone is in a pocket, and its deadlines still run.
            // The memory provider keeps it until the server stops; a real app names a durable one here (ADO.NET, Redis,
            // Azure, ...) and nothing else changes.
            const string storageName = "orders";
            silo.AddMemoryGrainStorage(storageName);

            silo.AddGrainWire(gw => gw
                .ConfigureRoom("order", room =>
                {
                    room.StorageProvider = storageName;
                    room.GracePeriod = TimeSpan.FromSeconds(options.GraceSeconds);

                    // Every step and note of one order. The positions are not kept, so a long ride adds nothing here.
                    room.History.MaxEvents = 200;
                })
                // The city needs no storage: a second after a restart every phone has told it the position again.
                .ConfigureRoom("city", room => room.GracePeriod = TimeSpan.FromSeconds(options.GraceSeconds))
                // An order that comes in while a shop's screen is off waits on the shop's own channel.
                .ConfigureUserChannels(channel => channel.StorageProvider = storageName));
        });

        builder.Services.AddGrainWireGateway(o =>
        {
            o.UserChannels = true;

            // An order is a room, and the one who places it creates it.
            o.RoomCreationsPerMinute = 60;
        });

        bool simulate = options.Simulate ?? builder.Environment.IsDevelopment();
        if (simulate)
        {
            // The simulated phones and tills connect to this server's own address, like real ones.
            builder.Services.AddSimulatedCity(new SimulatorOptions
            {
                Pace = options.Pace,
                Couriers = options.Couriers,
                Customers = options.Customers,
            });
        }

        // The live view of the open rooms, at /grainwire. Only in Development: it has no sign-in here, and shows every
        // order's state, the code at the door included. An app that keeps it in Production maps it with
        // RequireAuthorization(...).
        if (builder.Environment.IsDevelopment())
        {
            builder.Services.AddGrainWireDashboard();
        }

        WebApplication app = builder.Build();

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGrainWire();
        app.MapStreets();
        if (simulate)
        {
            app.MapSimulatedCity();
        }

        if (app.Environment.IsDevelopment())
        {
            app.MapGrainWireDashboard();

            // Anyone who can reach them can answer for any shop, so they are mapped only in Development. A real app
            // puts them behind the sign-in of the tills.
            app.MapTill();
        }

        return app;
    }
}
