using System.Buffers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GrainWire.Rules.Internal;

/// <summary>The room types that have a rules service, as <see cref="RulesSiloExtensions.AddRules"/> added them.</summary>
internal sealed class RulesRegistrations
{
    private readonly HashSet<string> _roomTypes = new(StringComparer.Ordinal);

    /// <summary>The room types.</summary>
    public IReadOnlyCollection<string> RoomTypes => _roomTypes;

    /// <summary>Adds a room type; adding it again does nothing.</summary>
    /// <param name="roomType">The room type.</param>
    public void Add(string roomType) => _roomTypes.Add(roomType);

    /// <summary>Whether the room type has a rules service.</summary>
    /// <param name="roomType">The room type.</param>
    /// <returns>True when <see cref="RulesSiloExtensions.AddRules"/> was called for it.</returns>
    public bool Contains(string roomType) => _roomTypes.Contains(roomType);
}

/// <summary>
/// The client of each room type, made when the first room of the type needs it, and disposed with the silo.
/// </summary>
/// <param name="services">Where a <see cref="RulesOptions.HandlerFactory"/> gets its services from.</param>
/// <param name="options">The options of each room type.</param>
/// <param name="registrations">The room types that have a rules service.</param>
internal sealed class RulesClients(IServiceProvider services, IOptionsMonitor<RulesOptions> options, RulesRegistrations registrations)
    : IDisposable
{
    private readonly Dictionary<string, RulesClient> _clients = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>
    /// The client of a room type.
    /// </summary>
    /// <param name="roomType">The room type.</param>
    /// <returns>The client, the same one for every room of the type.</returns>
    /// <exception cref="InvalidOperationException">The room type has no <see cref="RulesSiloExtensions.AddRules"/>.</exception>
    public RulesClient Get(string roomType)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_clients.TryGetValue(roomType, out RulesClient? client))
            {
                return client;
            }

            if (!registrations.Contains(roomType))
            {
                throw NotRegistered(roomType);
            }

            // A copy: options that change later do not change a client that is in use.
            RulesOptions settings = options.Get(roomType).Clone();
            if (settings.Validate(roomType) is [string first, ..])
            {
                throw new InvalidOperationException(first);
            }

            HttpMessageHandler handler = settings.HandlerFactory?.Invoke(services) ?? RulesClient.CreateHandler(settings);
            client = new RulesClient(roomType, settings, handler, ArrayPool<byte>.Shared,
                services.GetService<TimeProvider>() ?? TimeProvider.System);
            _clients.Add(roomType, client);
            return client;
        }
    }

    /// <summary>Disposes every client and its handler.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (RulesClient client in _clients.Values)
            {
                client.Dispose();
            }

            _clients.Clear();
        }
    }

    /// <summary>The error of a rules room whose room type has no rules service.</summary>
    /// <param name="roomType">The room type.</param>
    /// <returns>The exception.</returns>
    public static InvalidOperationException NotRegistered(string roomType) =>
        new($"The room type '{roomType}' is a rules room, but it has no rules service: add one with AddRules(\"{roomType}\", ...) in AddGrainWire.");
}
