using System.Text;

namespace Beryllium.API
{
    /// <summary>Argument checks that copy what they check, so a handler cannot change a record afterwards.</summary>
    internal static class Require
    {
        public static string NotBlank(string? value, string name) => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Must not be blank.", name) : value;

        public static string AttributeName(string? value, string name)
        {
            string text = NotBlank(value, name);
            // A name or an OID, so a mistake fails in the handler and not halfway through the write-back. Inner spaces stay:
            // eDirectory has names like "Login Disabled".
            if (text.AsSpan().IndexOfAny("\r\n\0:") >= 0 || !char.IsAsciiLetterOrDigit(text[0]) || char.IsWhiteSpace(text[^1]))
            {
                throw new ArgumentException("Must start with a letter or digit, not end with whitespace, and not contain CR, LF, NUL or ':'.", name);
            }

            return text;
        }

        /// <summary>
        /// One RDN, such as <c>cn=jane</c>, <c>cn=Doe\, Jane</c> or <c>cn=jane+uid=7</c>: each part an attribute type (a
        /// name or OID: letters, digits, '-' and '.'), '=' and a value that is not empty, with no unescaped ',' or ';',
        /// which would make it a DN (the new DN would then be that DN under the old parent, and the rename would go
        /// elsewhere), and no '\' at the end, which would escape the ',' the new DN is joined with. A value of only spaces
        /// is empty (unescaped spaces at the ends of a value are not part of it; write <c>cn=\ </c> for a space), and CR,
        /// LF and NUL are refused as in attribute names.
        /// </summary>
        public static string Rdn(string? value, string name)
        {
            string text = NotBlank(value, name);
            if (text.AsSpan().IndexOfAny("\r\n\0") >= 0)
            {
                throw new ArgumentException("Must not contain CR, LF or NUL.", name);
            }

            int partStart = 0;
            bool escaped = false; // the character before was an unescaped '\', so this one is part of the value
            for (int i = 0; i < text.Length; i++)
            {
                if (escaped)
                {
                    escaped = false;
                    continue;
                }

                switch (text[i])
                {
                    case '\\':
                        escaped = true;
                        break;
                    case ',' or ';':
                        throw new ArgumentException("Must be one RDN (like cn=jane), not a DN; escape a ',' in the value as \\,.", name);
                    case '+':
                        ValidateRdnPart(text.AsSpan(partStart, i - partStart), name);
                        partStart = i + 1;
                        break;
                }
            }

            if (escaped)
            {
                throw new ArgumentException("Must not end with an unescaped '\\'; write a '\\' in the value as \\\\.", name);
            }

            ValidateRdnPart(text.AsSpan(partStart), name);
            return text;
        }

        /// <summary>One <c>type=value</c> of an RDN. An attribute type holds no '\', so the first '=' is never an escaped one.</summary>
        private static void ValidateRdnPart(ReadOnlySpan<char> part, string name)
        {
            int equals = part.IndexOf('=');
            if (equals < 0 || !IsAttributeType(part[..equals]) || part[(equals + 1)..].IsWhiteSpace())
            {
                throw new ArgumentException("Must be an RDN like cn=jane: an attribute, '=' and a value, or several joined by '+'.", name);
            }
        }

        private static bool IsAttributeType(ReadOnlySpan<char> type)
        {
            if (type.IsEmpty || !char.IsAsciiLetterOrDigit(type[0]))
            {
                return false;
            }

            foreach (char c in type)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.'))
                {
                    return false;
                }
            }
            return true;
        }

        public static IReadOnlyList<T> NotEmpty<T>(IReadOnlyList<T>? items, string name)
            where T : class
        {
            ArgumentNullException.ThrowIfNull(items, name);
            T[] copy = [.. items];
            if (copy.Length == 0)
            {
                throw new ArgumentException("Needs at least one item.", name);
            }

            if (Array.IndexOf(copy, null) >= 0)
            {
                throw new ArgumentException("Must not contain null.", name);
            }

            return copy;
        }

        /// <summary>The values, copied; there must be at least one. The record they go to checks each of them.</summary>
        public static T[] AtLeastOne<T>(IEnumerable<T>? values, string name)
        {
            ArgumentNullException.ThrowIfNull(values, name);
            T[] copy = [.. values];
            return copy.Length == 0 ? throw new ArgumentException("Needs at least one value.", name) : copy;
        }

        public static IReadOnlyList<byte[]> Values(IReadOnlyList<byte[]>? values, string name, bool mayBeEmpty)
        {
            ArgumentNullException.ThrowIfNull(values, name);
            byte[][] copy = new byte[values.Count][];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = values[i]?.ToArray() ?? throw new ArgumentException("A value is null.", name);
            }

            if (copy.Length == 0 && !mayBeEmpty)
            {
                throw new ArgumentException("Needs at least one value.", name);
            }

            return copy;
        }

        public static IReadOnlyList<byte[]> Utf8(string[]? values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return [.. values.Select(static v => Encoding.UTF8.GetBytes(v ?? throw new ArgumentException("A value is null.", nameof(values))))];
        }
    }
}