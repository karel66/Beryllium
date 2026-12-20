using System.Text;

namespace Beryllium.API
{
    /// <summary>Writes LDIF lines.</summary>
    internal static class Ldif
    {
        /// <summary>Writes <c>name: value</c>, or <c>name:: base64</c> when the value is not an RFC 2849 SAFE-STRING.</summary>
        public static void Line(StringBuilder text, string name, byte[] value)
        {
            if (IsSafe(value))
            {
                text.Append(name).Append(": ").Append(Encoding.ASCII.GetString(value)).Append('\n');
            }
            else
            {
                text.Append(name).Append(":: ").Append(Convert.ToBase64String(value)).Append('\n');
            }
        }

        private static bool IsSafe(byte[] value)
        {
            if (value.Length == 0)
            {
                return true;
            }

            if (value[0] is (byte)' ' or (byte)':' or (byte)'<' || value[^1] == (byte)' ')
            {
                return false;
            }

            foreach (byte b in value)
            {
                if (b is 0 or 10 or 13 or > 0x7F)
                {
                    return false;
                }
            }

            return true;
        }
    }
}