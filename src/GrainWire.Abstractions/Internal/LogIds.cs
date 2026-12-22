using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Orleans.Configuration;

namespace GrainWire.Internal;

/// <summary>
/// Names rooms in log lines as <see cref="GrainWireLogOptions"/> says: by a value that stands for the id, or by the id.
/// Every line of GrainWire that names a room passes the room through <see cref="Room(RoomAddress)"/>, and the exception it logs
/// through <see cref="Exception(System.Exception?, RoomAddress)"/>; a test reads the sources to keep it so. Immutable, so one instance serves every
/// thread.
/// </summary>
internal sealed class LogIds
{
    /// <summary>What the default key is made from, before the cluster's <c>ServiceId</c>.</summary>
    internal const string DefaultKeyLabel = "GrainWire log ids/";

    /// <summary>
    /// The shortest id that is also looked for on its own in an exception's text. A shorter one would be found inside
    /// words and numbers, and replacing it there would mangle the text; the address <c>type/id</c> is looked for whatever
    /// the id's length.
    /// </summary>
    internal const int MinIdLengthInText = 8;

    // Room addresses are at most 257 bytes (two segments of 128 and a slash); a user channel's id is a player id, which
    // may be longer, and is then hashed from a rented buffer.
    private const int StackBytes = 512;

    private readonly byte[] _key;

    /// <summary>Creates the names from the app's options and the cluster's <c>ServiceId</c>, the default key's source.</summary>
    public LogIds(IOptions<GrainWireLogOptions> options, IOptions<ClusterOptions> cluster)
        : this(options.Value, cluster.Value.ServiceId)
    {
    }

    /// <summary>Creates the names from options and a <c>ServiceId</c>.</summary>
    /// <param name="options">The options; their key is copied, so a later change to the array changes nothing.</param>
    /// <param name="serviceId">The cluster's <c>ServiceId</c>, used when <paramref name="options"/> has no key.</param>
    internal LogIds(GrainWireLogOptions options, string? serviceId)
    {
        RawIds = options.RawIds;
        _key = options.IdKey is { } key ? [.. key] : DefaultKey(serviceId ?? "");
    }

    /// <summary>Whether rooms are named by their ids.</summary>
    public bool RawIds { get; }

    /// <summary>
    /// The registered names, or, in a silo without <c>AddGrainWire</c>, names with the default options and the
    /// silo's <c>ServiceId</c>: the same fallback rooms use for their options and serializer.
    /// </summary>
    public static LogIds For(IServiceProvider services) =>
        services.GetService<LogIds>()
        ?? new LogIds(new GrainWireLogOptions(), services.GetService<IOptions<ClusterOptions>>()?.Value.ServiceId);

    /// <summary>Registers the options, their check when the host starts, and the names. Safe to call more than once.</summary>
    internal static void Register(IServiceCollection services)
    {
        services.AddOptions<GrainWireLogOptions>().ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<GrainWireLogOptions>, GrainWireLogOptionsCheck>());
        services.TryAddSingleton<LogIds>();
    }

    /// <summary>The default key: SHA-256 of <see cref="DefaultKeyLabel"/> and the <c>ServiceId</c>, in UTF-8.</summary>
    internal static byte[] DefaultKey(string serviceId) => SHA256.HashData(Encoding.UTF8.GetBytes(DefaultKeyLabel + serviceId));

    /// <summary>
    /// The room of a key <c>type/id</c>, as the gateway keeps it. The type ends at the first slash: a room type cannot
    /// contain one.
    /// </summary>
    public static RoomAddress Address(string roomKey)
    {
        int slash = roomKey.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? new RoomAddress("", roomKey) : new RoomAddress(roomKey[..slash], roomKey[(slash + 1)..]);
    }

    /// <summary>What a log line writes for the room's id: the value that stands for it, or the id itself.</summary>
    public string Room(RoomAddress room) => RawIds ? room.Id : Value(room);

    /// <summary>What a log line writes for the id of the room of a key <c>type/id</c>.</summary>
    public string Room(string roomKey) => Room(Address(roomKey));

    /// <summary>The type of the room of a key <c>type/id</c>, which log lines write as it is.</summary>
    public static string TypeOf(string roomKey) => Address(roomKey).Type;

    /// <summary>As <see cref="Exception(System.Exception?, RoomAddress)"/>, for the room of a key <c>type/id</c>.</summary>
    public Exception? Exception(Exception? exception, string roomKey) =>
        exception is null || RawIds ? exception : Exception(exception, Address(roomKey));

    /// <summary>
    /// The exception a log line about <paramref name="room"/> passes on: the same one when ids are written, or when
    /// its text holds neither the room's address nor, for an id of at least <see cref="MinIdLengthInText"/>
    /// characters, its id; otherwise a <see cref="RedactedException"/> whose text is the original's with them replaced.
    /// The address of a shorter id is not replaced where more of an id follows it: that is another room.
    /// </summary>
    public Exception? Exception(Exception? exception, RoomAddress room)
    {
        if (exception is null || RawIds)
        {
            return exception;
        }

        string text;
        string message;
        try
        {
            text = exception.ToString();
            message = exception.Message;
        }
        catch (Exception failure)
        {
            // The text cannot be read, so it cannot be checked either: log what can be said without it. A provider that
            // wrote the original would fail on it the same way.
            string unreadable = $"{exception.GetType().FullName}: the text of this exception could not be read ({failure.GetType().FullName}).";
            return new RedactedException(exception, unreadable, unreadable, null);
        }

        // A long id is looked for anywhere, which finds the address too, since the address ends with it. A short one
        // only in its address, and only where the address ends: "chess/7" is not found in "chess/70", another room.
        bool anywhere = room.Id.Length >= MinIdLengthInText;
        string find = anywhere ? room.Id : room.ToString();
        if (room.Id.Length == 0 || !text.Contains(find, StringComparison.Ordinal))
        {
            return exception;
        }

        string value = Value(room);
        string replace = anywhere ? value : $"{room.Type}/{value}";
        if (ReplaceAll(text, find, replace, anywhere) is not { } redacted)
        {
            return exception;
        }

        string? stackTrace = ReadStackTrace(exception);
        return new RedactedException(
            exception,
            ReplaceAll(message, find, replace, anywhere) ?? message,
            redacted,
            stackTrace is null ? null : ReplaceAll(stackTrace, find, replace, anywhere) ?? stackTrace);
    }

    /// <summary>
    /// <paramref name="text"/> with <paramref name="find"/> replaced wherever it is, or, unless
    /// <paramref name="anywhere"/>, wherever no more of a room id follows it; null when it is nowhere.
    /// </summary>
    private static string? ReplaceAll(string text, string find, string replace, bool anywhere)
    {
        StringBuilder? built = null;
        int copied = 0;
        for (int at = text.IndexOf(find, StringComparison.Ordinal); at >= 0; at = text.IndexOf(find, at + 1, StringComparison.Ordinal))
        {
            int end = at + find.Length;
            if (at < copied || (!anywhere && GoesOn(text, end)))
            {
                continue;
            }

            built ??= new StringBuilder(text.Length);
            built.Append(text, copied, at - copied).Append(replace);
            copied = end;
        }

        return built?.Append(text, copied, text.Length - copied).ToString();
    }

    // Whether a room id goes on at this place: a letter, a digit or '_', or '.', '-' or '~' before one of those. A
    // full stop that ends a sentence does not.
    private static bool GoesOn(string text, int at) =>
        at < text.Length && (IsIdLetter(text[at]) || (text[at] is '.' or '-' or '~' && at + 1 < text.Length && IsIdLetter(text[at + 1])));

    private static bool IsIdLetter(char c) => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static string? ReadStackTrace(Exception exception)
    {
        try
        {
            return exception.StackTrace;
        }
        catch (Exception)
        {
            // An exception type that fails here fails in ToString too, which was read above; nothing more to keep.
            return null;
        }
    }

    private string Value(RoomAddress room)
    {
        int length = Encoding.UTF8.GetByteCount(room.Type) + 1 + Encoding.UTF8.GetByteCount(room.Id);
        byte[]? rented = null;
        Span<byte> input = length <= StackBytes ? stackalloc byte[StackBytes] : (rented = ArrayPool<byte>.Shared.Rent(length));
        try
        {
            int written = Encoding.UTF8.GetBytes(room.Type, input);
            input[written++] = (byte)'/';
            written += Encoding.UTF8.GetBytes(room.Id, input[written..]);
            Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
            HMACSHA256.HashData(_key, input[..written], mac);
            return $"#{BinaryPrimitives.ReadUInt64BigEndian(mac):x16}";
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}

/// <summary>Refuses a <see cref="GrainWireLogOptions.IdKey"/> that is too short, when the host starts.</summary>
internal sealed class GrainWireLogOptionsCheck : IValidateOptions<GrainWireLogOptions>
{
    public ValidateOptionsResult Validate(string? name, GrainWireLogOptions options) =>
        options.IdKey is { Length: < GrainWireLogOptions.MinIdKeyBytes } key
            ? ValidateOptionsResult.Fail(
                $"GrainWireLogOptions.IdKey has {key.Length} bytes; it needs at least {GrainWireLogOptions.MinIdKeyBytes}. " +
                "Make one with 'openssl rand -base64 32' and give the same one to every silo and gateway.")
            : ValidateOptionsResult.Success;
}
