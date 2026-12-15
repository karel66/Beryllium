using Beryllium.API;
using Beryllium.Options;

namespace Beryllium.Http;

/// <summary>
/// Signs each POST with <see cref="BerylliumSignature"/> (in Beryllium.API, which receivers use too), keyed with the
/// decoded <see cref="RestOptions.Seed"/>, at the current time. This class adds only what the service needs besides the
/// shared code: the clock, and reading the seed setting, which may be encrypted with <c>Beryllium.exe --protect</c>.
/// </summary>
public sealed class RequestSigner(byte[] key, TimeProvider timeProvider)
{
    public const string TimestampHeader = BerylliumSignature.TimestampHeader;
    public const string SignatureHeader = BerylliumSignature.SignatureHeader;

    /// <summary>The two header values for one attempt, signed at the current time.</summary>
    public (string Timestamp, string Signature) Sign(Guid deliveryId, ReadOnlySpan<byte> body) =>
        BerylliumSignature.Sign(key, deliveryId, body, timeProvider.GetUtcNow());

    /// <summary>
    /// Checks a receiver's answer to the attempt for <paramref name="deliveryId"/>: signed like a request, over the
    /// answer's raw bytes, within <see cref="BerylliumSignature.DefaultTolerance"/> of this clock.
    /// </summary>
    public SignatureCheck Verify(Guid deliveryId, string? timestamp, string? signature, ReadOnlySpan<byte> body) =>
        BerylliumSignature.Verify(key, timestamp, signature, deliveryId, body, timeProvider.GetUtcNow(), BerylliumSignature.DefaultTolerance);

    /// <summary>
    /// The key in a seed setting: <see cref="BerylliumSignature.SeedLength"/> base32 characters, or that seed encrypted with
    /// <c>Beryllium.exe --protect</c> (<c>cms:…</c>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The seed is missing, malformed or does not decrypt here. The message never contains it.</exception>
    public static byte[] DecodeSeed(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
        {
            throw new InvalidOperationException($"it is required: {BerylliumSignature.SeedLength} base32 characters (A-Z, 2-7), or that seed encrypted with Beryllium.exe --protect.");
        }

        string seed = setting.Trim();
        if (seed.StartsWith(ProtectedPassword.Prefix, StringComparison.Ordinal))
        {
            try { seed = ProtectedPassword.Unprotect(seed).Trim(); }
            catch (InvalidOperationException ex) { throw new InvalidOperationException($"it cannot be decrypted: {ex.Message}", ex); }
        }
        try { return BerylliumSignature.KeyFromSeed(seed); }
        catch (FormatException) { throw new InvalidOperationException($"it must be exactly {BerylliumSignature.SeedLength} base32 characters (A-Z, 2-7), without spaces or '=' (or such a seed encrypted with Beryllium.exe --protect)."); }
    }

    /// <summary>Why a seed setting cannot be used, or null when it can.</summary>
    public static string? SeedProblem(string? setting)
    {
        try { DecodeSeed(setting); return null; }
        catch (InvalidOperationException ex) { return ex.Message; }
    }
}