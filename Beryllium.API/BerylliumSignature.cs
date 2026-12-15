using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Beryllium.API
{
    /// <summary>
    /// The signature Beryllium puts on each POST, so a receiver can check that it comes from a holder of the seed, that the
    /// body is unchanged and that it is recent. Two headers are sent:
    /// <list type="bullet">
    /// <item><c>X-Beryllium-Timestamp</c>: Unix time in seconds when the attempt is sent.</item>
    /// <item><c>X-Beryllium-Signature</c>: <c>sha256=</c> and the lowercase hex HMAC-SHA256, keyed with the decoded seed, of
    /// the UTF-8 bytes of <c>{timestamp}.{deliveryId}.{body}</c>: the timestamp header, the delivery id as in
    /// <c>X-Beryllium-Delivery-Id</c> (lowercase GUID with hyphens) and the body exactly as sent.</item>
    /// </list>
    /// Beryllium and receivers use this same code, so both sides compute the same value. A receiver checks a request with
    /// <see cref="Verify"/> over the raw body before parsing it, and refuses a signature it has already accepted within
    /// <see cref="DefaultTolerance"/> (a replay).
    /// </summary>
    public static class BerylliumSignature
    {
        public const string DeliveryIdHeader = "X-Beryllium-Delivery-Id";
        public const string TimestampHeader = "X-Beryllium-Timestamp";
        public const string SignatureHeader = "X-Beryllium-Signature";
        public const string SignaturePrefix = "sha256=";

        /// <summary>Length of the seed in base32 characters (20 bytes).</summary>
        public const int SeedLength = 32;

        /// <summary>
        /// How far a timestamp may be from the checking side's clock. Minutes, not seconds: clocks synchronised with NTP drift
        /// by a few seconds, and an attempt may wait in a queue before it is checked.
        /// </summary>
        public static readonly TimeSpan DefaultTolerance = TimeSpan.FromMinutes(5);

        /// <summary>The HMAC key of a plain seed: <see cref="SeedLength"/> base32 characters (surrounding spaces ignored).</summary>
        /// <exception cref="FormatException">The seed is not <see cref="SeedLength"/> base32 characters. The message never contains it.</exception>
        public static byte[] KeyFromSeed(string seed)
        {
            ArgumentNullException.ThrowIfNull(seed);
            string trimmed = seed.Trim();
            if (trimmed.Length != SeedLength || !Base32.IsValid(trimmed))
            {
                throw new FormatException($"The seed must be exactly {SeedLength} base32 characters (A-Z, 2-7), without spaces or '='.");
            }
            return Base32.Decode(trimmed);
        }

        /// <summary>The two header values for <paramref name="body"/>, signed at <paramref name="now"/>.</summary>
        public static (string Timestamp, string Signature) Sign(byte[] key, Guid deliveryId, ReadOnlySpan<byte> body, DateTimeOffset now)
        {
            long timestamp = now.ToUnixTimeSeconds();
            return (timestamp.ToString(CultureInfo.InvariantCulture), Compute(key, timestamp, deliveryId, body));
        }

        /// <summary>The signature header value (<c>sha256=</c> and lowercase hex) for a timestamp, delivery id and raw body.</summary>
        public static string Compute(byte[] key, long timestamp, Guid deliveryId, ReadOnlySpan<byte> body)
        {
            ArgumentNullException.ThrowIfNull(key);
            using IncrementalHash hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hmac.AppendData(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{timestamp}.{deliveryId:D}.")));
            hmac.AppendData(body);
            return SignaturePrefix + Convert.ToHexStringLower(hmac.GetHashAndReset());
        }

        /// <summary>
        /// Checks the header values <paramref name="timestamp"/> and <paramref name="signature"/> of a message about
        /// <paramref name="deliveryId"/> against its raw <paramref name="body"/>: the signature must match (compared in
        /// constant time) and the timestamp must be within <paramref name="tolerance"/> of <paramref name="now"/>.
        /// Replays within the tolerance are not detected here; the caller remembers the signatures it accepted.
        /// </summary>
        public static SignatureCheck Verify(byte[] key, string? timestamp, string? signature, Guid deliveryId, ReadOnlySpan<byte> body,
            DateTimeOffset now, TimeSpan tolerance)
        {
            ArgumentNullException.ThrowIfNull(key);
            if (string.IsNullOrWhiteSpace(timestamp) || string.IsNullOrWhiteSpace(signature))
            {
                return SignatureCheck.Missing;
            }
            if (!long.TryParse(timestamp.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
                || !signature.Trim().StartsWith(SignaturePrefix, StringComparison.Ordinal))
            {
                return SignatureCheck.Malformed;
            }

            byte[] expected = Encoding.ASCII.GetBytes(Compute(key, seconds, deliveryId, body));
            byte[] actual = Encoding.ASCII.GetBytes(signature.Trim().ToLowerInvariant());
            if (!CryptographicOperations.FixedTimeEquals(expected, actual))
            {
                return SignatureCheck.Mismatch;
            }
            // Checked after the signature, so an answer never says whether a forged message only had a bad time.
            return Math.Abs(now.ToUnixTimeSeconds() - seconds) > tolerance.TotalSeconds ? SignatureCheck.Skewed : SignatureCheck.Ok;
        }
    }

    /// <summary>Result of <see cref="BerylliumSignature.Verify"/>.</summary>
    public enum SignatureCheck
    {
        /// <summary>The signature matches and the timestamp is recent.</summary>
        Ok,

        /// <summary>The timestamp or signature header is missing or empty.</summary>
        Missing,

        /// <summary>The timestamp is not a whole number of seconds, or the signature does not start with <c>sha256=</c>.</summary>
        Malformed,

        /// <summary>The signature does not match: another seed, or the body, delivery id or timestamp was changed.</summary>
        Mismatch,

        /// <summary>The signature matches but the timestamp is too far from this clock (a late replay, or clocks apart).</summary>
        Skewed,
    }
}