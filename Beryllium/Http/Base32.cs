namespace Beryllium.Http;

/// <summary>RFC 4648 base32 (A-Z, 2-7) decoding. Case-insensitive; padding ('=') is not accepted. Same as Rubidium's.</summary>
internal static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static bool IsValid(string? text) => text is not null && text.All(c => char.IsAscii(c) && Alphabet.Contains(char.ToUpperInvariant(c)));

    public static byte[] Decode(string text)
    {
        if (!IsValid(text))
            throw new FormatException("The text is not base32 (A-Z, 2-7).");

        var bytes = new byte[text.Length * 5 / 8];
        int buffer = 0, bits = 0, index = 0;
        foreach (var c in text)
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
