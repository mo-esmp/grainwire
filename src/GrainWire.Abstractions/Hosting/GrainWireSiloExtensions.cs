using System.Diagnostics.Metrics;
using System.Text.Json;
using GrainWire.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orleans.Runtime.Hosting;

namespace GrainWire;

/// <summary>
/// Extension methods that add GrainWire to an Orleans silo.
/// </summary>
public static class GrainWireSiloExtensions
{
    /// <summary>
    /// Registers what room grains need in this silo, and <see cref="IRoomCommands"/> for server code that runs in it.
    /// </summary>
    /// <param name="builder">The silo builder to register GrainWire on.</param>
    /// <param name="configure">Optional callback to configure room types and the payload serializer.</param>
    /// <returns>The same <paramref name="builder"/>, for chaining.</returns>
    public static ISiloBuilder AddGrainWire(this ISiloBuilder builder, Action<GrainWireSiloBuilder>? configure = null)
    {
        builder.Services.AddOptions<RoomOptions>();
        builder.Services.TryAddSingleton<IRoomSerializer>(_ => new JsonRoomSerializer());
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IRoomCommands, RoomCommands>();
        builder.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>, RoomGrainValidator>();
        builder.Services.TryAddSingleton<RoomTable>();
        builder.Services.TryAddSingleton<ProblemLog>();
        LogIds.Register(builder.Services);
        builder.Services.TryAddSingleton(services =>
            new RoomMetrics(services.GetRequiredService<RoomTable>(), services.GetService<IMeterFactory>()));
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ILifecycleParticipant<ISiloLifecycle>, RoomMetricsStarter>());

        // The inspector of each silo: placed on the silo its key names, and found without asking another silo.
        builder.Services.AddPlacementDirector<SiloKeyedPlacement, SiloKeyedPlacementDirector>();
        builder.Services.AddGrainDirectory(InspectorDirectory.Name, static (_, _) => new InspectorDirectory());

        // The user channel holds notices, not a room's content: it keeps fewer, for less long. Set before the app's
        // own settings, so ConfigureAllRooms and ConfigureUserChannels change them.
        builder.Services.Configure<RoomOptions>(UserChannel.RoomType, static options =>
        {
            options.History.MaxEvents = GrainWireSiloBuilder.UserChannelMaxEvents;
            options.History.MaxBytes = GrainWireSiloBuilder.UserChannelMaxBytes;
            options.History.MaxAge = GrainWireSiloBuilder.UserChannelMaxAge;
        });
        configure?.Invoke(new GrainWireSiloBuilder(builder.Services));
        return builder;
    }
}

/// <summary>
/// Fluent builder passed to the callback of <see cref="GrainWireSiloExtensions.AddGrainWire"/>.
/// </summary>
public sealed class GrainWireSiloBuilder
{
    /// <summary>The user channel's <see cref="RoomHistoryOptions.MaxEvents"/> unless the app sets it.</summary>
    internal const int UserChannelMaxEvents = 100;

    /// <summary>The user channel's <see cref="RoomHistoryOptions.MaxBytes"/> unless the app sets it.</summary>
    internal const long UserChannelMaxBytes = 64 * 1024;

    /// <summary>The user channel's <see cref="RoomHistoryOptions.MaxAge"/> unless the app sets it.</summary>
    internal static readonly TimeSpan UserChannelMaxAge = TimeSpan.FromDays(7);

    internal GrainWireSiloBuilder(IServiceCollection services) => Services = services;

    /// <summary>
    /// The service collection of the silo being configured.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Settings for one room type (the name given to <see cref="RoomTypeAttribute"/>).
    /// </summary>
    /// <param name="roomType">The room type name.</param>
    /// <param name="configure">Callback that changes the options of that room type.</param>
    /// <returns>This builder, for chaining.</returns>
    public GrainWireSiloBuilder ConfigureRoom(string roomType, Action<RoomOptions> configure)
    {
        Services.Configure(roomType, configure);
        return this;
    }

    /// <summary>
    /// Settings of the user channel, the room every player has for notices from server code
    /// (<see cref="IRoomCommands.SendToUserAsync"/>). Its room type is <c>$user</c>. Its defaults are a room's, with a
    /// smaller history: <see cref="RoomHistoryOptions.MaxEvents"/> 100, <see cref="RoomHistoryOptions.MaxBytes"/>
    /// 64 KiB and <see cref="RoomHistoryOptions.MaxAge"/> 7 days. <see cref="ConfigureAllRooms"/> changes it too. Set a
    /// <see cref="RoomOptions.StorageProvider"/> to keep notices for users who have nothing open.
    /// </summary>
    /// <param name="configure">Callback that changes the options of the user channel.</param>
    /// <returns>This builder, for chaining.</returns>
    public GrainWireSiloBuilder ConfigureUserChannels(Action<RoomOptions> configure)
    {
        Services.Configure(UserChannel.RoomType, configure);
        return this;
    }

    /// <summary>
    /// Settings applied to every room type, before its own settings.
    /// </summary>
    /// <param name="configure">Callback that changes the options of every room type.</param>
    /// <returns>This builder, for chaining.</returns>
    public GrainWireSiloBuilder ConfigureAllRooms(Action<RoomOptions> configure)
    {
        Services.ConfigureAll(configure);
        return this;
    }

    /// <summary>
    /// Adds a step that runs around every command of every room type: see <see cref="IRoomCommandFilter"/>.
    /// </summary>
    /// <remarks>
    /// The filter is registered as a singleton, unless the app has registered <typeparamref name="TFilter"/> itself:
    /// one instance serves every room of the silo. Filters run in the order they were added, whichever overload added
    /// them, the first outermost; a room's own <c>AroundCommand</c> runs after them, next to the handler. A type added
    /// twice runs once, where it was first added. A filter whose services are missing stops the silo when it starts.
    /// </remarks>
    /// <typeparam name="TFilter">The filter's type.</typeparam>
    /// <returns>This builder, for chaining.</returns>
    public GrainWireSiloBuilder AddCommandFilter<TFilter>() where TFilter : class, IRoomCommandFilter
    {
        RegisterCommandFilter<TFilter>();
        Services.ConfigureAll<RoomOptions>(static options => options.AddCommandFilter(typeof(TFilter)));
        return this;
    }

    /// <summary>
    /// Adds a step that runs around every command of one room type: see <see cref="IRoomCommandFilter"/> and
    /// <see cref="AddCommandFilter{TFilter}()"/>.
    /// </summary>
    /// <typeparam name="TFilter">The filter's type.</typeparam>
    /// <param name="roomType">The room type name (the name given to <see cref="RoomTypeAttribute"/>).</param>
    /// <returns>This builder, for chaining.</returns>
    /// <exception cref="ArgumentException"><paramref name="roomType"/> is empty.</exception>
    public GrainWireSiloBuilder AddCommandFilter<TFilter>(string roomType) where TFilter : class, IRoomCommandFilter
    {
        ArgumentException.ThrowIfNullOrEmpty(roomType);
        RegisterCommandFilter<TFilter>();
        Services.Configure<RoomOptions>(roomType, static options => options.AddCommandFilter(typeof(TFilter)));
        return this;
    }

    /// <summary>
    /// Replaces the payload serializer. v1 envelopes are JSON, so it must produce valid JSON.
    /// </summary>
    /// <param name="serializer">The serializer to use for app payloads.</param>
    /// <returns>This builder, for chaining.</returns>
    public GrainWireSiloBuilder UseSerializer(IRoomSerializer serializer)
    {
        Services.Replace(ServiceDescriptor.Singleton(serializer));
        return this;
    }

    /// <summary>
    /// Uses the built-in JSON serializer with custom options.
    /// </summary>
    /// <param name="options">The System.Text.Json options for app payloads.</param>
    /// <returns>This builder, for chaining.</returns>
    public GrainWireSiloBuilder UseJson(JsonSerializerOptions options) => UseSerializer(new JsonRoomSerializer(options));

    private void RegisterCommandFilter<TFilter>() where TFilter : class, IRoomCommandFilter
    {
        Services.TryAddSingleton<TFilter>();

        // The step that resolves and chains them, once for the silo however many filters there are.
        Services.TryAddEnumerable(ServiceDescriptor.Singleton<IPostConfigureOptions<RoomOptions>, CommandFilterSetup>());
    }
}
