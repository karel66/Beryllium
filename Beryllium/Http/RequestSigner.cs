using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Beryllium.Options;

namespace Beryllium.Http;

/// <summary>
/// Signs each POST so a receiver can check that it comes from a holder of the seed, that the body is unchanged and that
/// it is recent. Two headers are sent:
/// <list type="bullet">
/// <item><c>X-Beryllium-Timestamp</c>: Unix time in seconds when the attempt is sent.</item>
/// <item><c>X-Beryllium-Signature</c>: <c>sha256=</c> and the lowercase hex HMAC-SHA256, keyed with the decoded seed, of
/// the UTF-8 bytes of <c>{timestamp}.{deliveryId}.{body}</c>: the timestamp header, the delivery id as in
/// <c>X-Beryllium-Delivery-Id</c> (lowercase GUID with hyphens) and the body exactly as sent.</item>
/// </list>
/// The receiver recomputes the signature over the raw body before parsing it, compares in constant time, and refuses a
/// timestamp too far from its own clock (minutes, not seconds) and a signature it has seen within that window.
/// </summary>
public sealed class RequestSigner(byte[] key, TimeProvider timeProvider)
{
    public const string TimestampHeader = "X-Beryllium-Timestamp";
    public const string SignatureHeader = "X-Beryllium-Signature";
    public const string SignaturePrefix = "sha256=";

    /// <summary>Length of the seed in base32 characters (20 bytes).</summary>
    public const int SeedLength = 32;

    /// <summary>The two header values for one attempt, signed at the current time.</summary>
    public (string Timestamp, string Signature) Sign(Guid deliveryId, ReadOnlySpan<byte> body)
    {
        long timestamp = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        return (timestamp.ToString(CultureInfo.InvariantCulture), Compute(key, timestamp, deliveryId, body));
    }

    /// <summary>The signature header value for a timestamp, delivery id and raw body.</summary>
    internal static string Compute(byte[] key, long timestamp, Guid deliveryId, ReadOnlySpan<byte> body)
    {
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hmac.AppendData(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{timestamp}.{deliveryId:D}.")));
        hmac.AppendData(body);
        return SignaturePrefix + Convert.ToHexStringLower(hmac.GetHashAndReset());
    }

    /// <summary>
    /// The key in a seed setting: <see cref="SeedLength"/> base32 characters, or that seed encrypted with
    /// <c>Beryllium.exe --protect</c> (<c>cms:…</c>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The seed is missing, malformed or does not decrypt here. The message never contains it.</exception>
    public static byte[] DecodeSeed(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            throw new InvalidOperationException($"it is required: {SeedLength} base32 characters (A-Z, 2-7), or that seed encrypted with Beryllium.exe --protect.");
        string seed = setting.Trim();
        if (seed.StartsWith(ProtectedPassword.Prefix, StringComparison.Ordinal))
        {
            try { seed = ProtectedPassword.Unprotect(seed).Trim(); }
            catch (InvalidOperationException ex) { throw new InvalidOperationException($"it cannot be decrypted: {ex.Message}", ex); }
        }
        if (seed.Length != SeedLength || !Base32.IsValid(seed))
            throw new InvalidOperationException($"it must be exactly {SeedLength} base32 characters (A-Z, 2-7), without spaces or '=' (or such a seed encrypted with Beryllium.exe --protect).");
        return Base32.Decode(seed);
    }

    /// <summary>Why a seed setting cannot be used, or null when it can.</summary>
    public static string? SeedProblem(string? setting)
    {
        try { DecodeSeed(setting); return null; }
        catch (InvalidOperationException ex) { return ex.Message; }
    }
}
