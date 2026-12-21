namespace Beryllium.Ldap
{
    /// <summary>Minimal BER writer (definite lengths, minimal integers).</summary>
    internal static class BerWriter
    {
        public static byte[] Element(byte tag, ReadOnlySpan<byte> content)
        {
            List<byte> buffer = new(content.Length + 6) { tag };
            if (content.Length < 0x80)
            {
                buffer.Add((byte)content.Length);
            }
            else
            {
                List<byte> lengthBytes = [];
                for (int n = content.Length; n > 0; n >>= 8)
                {
                    lengthBytes.Insert(0, (byte)(n & 0xFF));
                }

                buffer.Add((byte)(0x80 | lengthBytes.Count));
                buffer.AddRange(lengthBytes);
            }
            buffer.AddRange(content.ToArray());
            return [.. buffer];
        }

        public static byte[] Constructed(byte tag, IEnumerable<byte[]> children) =>
            Element(tag, children.SelectMany(c => c).ToArray());

        public static byte[] Integer(long value, byte tag = BerReader.Integer)
        {
            List<byte> bytes = [];
            long remaining = value;
            bool complete;
            do
            {
                bytes.Insert(0, (byte)(remaining & 0xFF));
                remaining >>= 8;
                // Two's complement: done once the rest is only sign bits, and the first byte's top bit already shows that sign.
                bool readsAsNegative = (bytes[0] & 0x80) != 0;
                bool restIsPositiveSign = remaining == 0;
                bool restIsNegativeSign = remaining == -1;
                complete = (restIsPositiveSign && !readsAsNegative) || (restIsNegativeSign && readsAsNegative);
            }
            while (!complete);
            return Element(tag, bytes.ToArray());
        }
    }
}