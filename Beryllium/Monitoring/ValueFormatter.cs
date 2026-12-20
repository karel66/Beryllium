using System.Text;

namespace Beryllium.Monitoring
{
    /// <summary>Renders attribute values for reports.</summary>
    public static class ValueFormatter
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

        // RFC 4517 and Novell eDirectory binary syntaxes (Binary, Certificate, Certificate List/Pair, JPEG, Octet String).
        private static readonly HashSet<string> BinarySyntaxes = new(StringComparer.OrdinalIgnoreCase)
        {
            "1.3.6.1.4.1.1466.115.121.1.5",
            "1.3.6.1.4.1.1466.115.121.1.8",
            "1.3.6.1.4.1.1466.115.121.1.9",
            "1.3.6.1.4.1.1466.115.121.1.10",
            "1.3.6.1.4.1.1466.115.121.1.28",
            "1.3.6.1.4.1.1466.115.121.1.40",
            "2.16.840.1.113719.1.1.5.1.9",
            "Octet String",
            "Stream",
        };

        /// <summary>UTF-8 text when the syntax is not binary and the bytes are printable text, otherwise "base64:...".</summary>
        public static string Format(byte[] value, string? syntax = null)
        {
            if (syntax is null || !BinarySyntaxes.Contains(syntax))
            {
                try
                {
                    string text = StrictUtf8.GetString(value);
                    if (text.Length > 1 && text[^1] == '\0')
                    {
                        text = text[..^1];
                    }

                    if (text.All(c => !char.IsControl(c) || c is '\r' or '\n' or '\t'))
                    {
                        return text;
                    }
                }
                catch (DecoderFallbackException)
                {
                }
            }
            return "base64:" + Convert.ToBase64String(value);
        }
    }
}