using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace GrainWire.Rules.Internal;

/// <summary>
/// Signs a request (decision 5 of the plan): HMAC-SHA256 with the shared secret over <c>&lt;timestamp&gt;.&lt;body&gt;</c>,
/// where the timestamp is the decimal Unix time in seconds sent in <see cref="TimestampHeader"/>. The signature goes
/// in <see cref="SignatureHeader"/> as <c>v1=</c> and 64 lowercase hex digits.
/// </summary>
/// <param name="secret">The shared secret, used as its UTF-8 bytes.</param>
internal sealed class RulesSigner(string secret)
{
    /// <summary>The header with the Unix time in seconds that the signature covers.</summary>
    public const string TimestampHeader = "GrainWire-Timestamp";

    /// <summary>The header with the signature.</summary>
    public const string SignatureHeader = "GrainWire-Signature";

    /// <summary>The scheme of the signature, in front of the hex digits.</summary>
    public const string Scheme = "v1=";

    private readonly byte[] _key = Encoding.UTF8.GetBytes(secret);

    /// <summary>
    /// Writes <c>&lt;timestamp&gt;.</c>, the part of the signed text that goes in front of the body. The body is
    /// then written right after it in the same buffer, so that one span holds all that is signed.
    /// </summary>
    /// <param name="output">The buffer the body follows in.</param>
    /// <param name="timestamp">The Unix time in seconds.</param>
    /// <returns>How many bytes were written: where the body starts.</returns>
    public static int WritePrefix(IBufferWriter<byte> output, long timestamp)
    {
        Span<byte> span = output.GetSpan(21);
        if (!Utf8Formatter.TryFormat(timestamp, span, out int digits))
        {
            throw new InvalidOperationException("The timestamp does not fit.");
        }

        span[digits] = (byte)'.';
        output.Advance(digits + 1);
        return digits + 1;
    }

    /// <summary>Signs <paramref name="signed"/>.</summary>
    /// <param name="signed">The timestamp, the dot and the body, as sent.</param>
    /// <returns>The value of <see cref="SignatureHeader"/>.</returns>
    public string Sign(ReadOnlySpan<byte> signed)
    {
        Span<byte> hash = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(_key, signed, hash);
        return string.Concat(Scheme, Convert.ToHexStringLower(hash));
    }
}
