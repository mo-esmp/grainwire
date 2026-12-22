using GrainWire;
using GrainWire.Dashboard;
using GrainWire.Server;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.UseOrleans(silo =>
{
    silo.UseLocalhostClustering(
        siloPort: builder.Configuration.GetValue("Orleans:SiloPort", 11111),
        gatewayPort: builder.Configuration.GetValue("Orleans:GatewayPort", 30000));

    const string storageName = "chess";
    silo.AddMemoryGrainStorage(storageName);

    silo.AddGrainWire(gw => gw.ConfigureRoom("chess", room =>
    {
        room.StorageProvider = storageName;
        room.GracePeriod = TimeSpan.FromSeconds(builder.Configuration.GetValue("Chess:GraceSeconds", 60));
    }));
});

// Both clients use JSON. The browser client asks for MessagePack instead when the page is opened with ?wire=msgpack.
builder.Services.AddGrainWireGateway(options => options.MessagePack = true);

// The live view of the active games, at /grainwire. Only in Development: it has no sign-in here, and shows every
// game's state. An app that keeps it in Production maps it with RequireAuthorization(...).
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
}

app.Run();
