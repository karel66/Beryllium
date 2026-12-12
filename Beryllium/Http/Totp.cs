using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Beryllium.Options;

namespace Beryllium.Http;

/// <summary>
/// Time-based one-time password (RFC 6238): HMAC-SHA1, 8 digits, a new code every second, the same as Rubidium's. The
/// server that checks the code must use the same seed, step and digit count, and its clock must agree with this machine's.
/// </summary>
public sealed class Totp(byte[] key, TimeProvider timeProvider)
{
    public const int Digits = 8;
    public const int StepSeconds = 1;

    /// <summary>Length of the seed in base32 characters (20 bytes).</summary>
    public const int SeedLength = 32;

    /// <summary>The code for the current time.</summary>
    public string Current() => Compute(key, timeProvider.GetUtcNow().ToUnixTimeSeconds() / StepSeconds);

    /// <summary>The code for a counter value (RFC 4226 HOTP with dynamic truncation).</summary>
    internal static string Compute(byte[] key, long counter)
    {
        Span<byte> message = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(message, counter);
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        HMACSHA1.HashData(key, message, hash);

        var offset = hash[^1] & 0x0F;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash.Slice(offset, 4)) & 0x7FFF_FFFF;
        return (value % 100_000_000).ToString("D8", CultureInfo.InvariantCulture);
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
