using System.Text;

namespace Beryllium.Tests
{
    /// <summary>Hand-rolled BER builders, independent of the code under test.</summary>
    internal static class TestBer
    {
        public static byte[] Tlv(byte tag, params byte[][] parts)
        {
            byte[] content = [.. parts.SelectMany(p => p)];
            byte[] length = content.Length < 0x80
                ? [(byte)content.Length]
                : [0x82, (byte)(content.Length >> 8), (byte)(content.Length & 0xFF)];
            return [tag, .. length, .. content];
        }

        public static byte[] Str(string s) => Tlv(0x04, Encoding.UTF8.GetBytes(s));

        public static byte[] Int(int v) => v < 0x80
            ? Tlv(0x02, [(byte)v])
            : Tlv(0x02, [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

        public static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(p => p)];

        public static byte[] Timestamp(int seconds, int replica, int counter) =>
            Tlv(0x30, Int(seconds), Int(replica), Int(counter));
    }
}