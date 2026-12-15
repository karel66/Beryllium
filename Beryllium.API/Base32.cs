namespace Beryllium.API
{
    /// <summary>
    /// RFC 4648 base32 (A-Z, 2-7) decoding, for the signing seed (<see cref="BerylliumSignature.KeyFromSeed"/>).
    /// Case-insensitive; padding ('=') is not accepted. Same as Rubidium's.
    /// </summary>
    public static class Base32
    {
        private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        /// <summary>True when <paramref name="text"/> has only base32 characters.</summary>
        public static bool IsValid(string? text) => text is not null && text.All(static c => char.IsAscii(c) && Alphabet.Contains(char.ToUpperInvariant(c)));

        /// <summary>The bytes of <paramref name="text"/>; trailing bits that do not fill a byte are ignored.</summary>
        /// <exception cref="FormatException">The text has a character outside A-Z and 2-7.</exception>
        public static byte[] Decode(string text)
        {
            if (!IsValid(text))
            {
                throw new FormatException("The text is not base32 (A-Z, 2-7).");
            }

            byte[] bytes = new byte[text.Length * 5 / 8];
            int buffer = 0, bits = 0, index = 0;
            foreach (char c in text)
            {
                buffer = (buffer << 5) | Alphabet.IndexOf(char.ToUpperInvariant(c));
                bits += 5;
                if (bits >= 8)
                {
                    bits -= 8;
                    bytes[index++] = (byte)(buffer >> bits);
                    buffer &= (1 << bits) - 1;
                }
            }
            return bytes;
        }
    }
}