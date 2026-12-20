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
            // An LDIF line that starts with '-' ends a modification and one that starts with '#' is a comment, so a name
            // must start with a letter or digit (a name or an OID). Inner spaces stay: eDirectory has names like "Login Disabled".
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
        /// LF and NUL are refused as in attribute names: they would break the LDIF a record is written as.
        /// </summary>
        public static string Rdn(string? value, string name)
        {
            const string Expected = "Must be an RDN like cn=jane: an attribute, '=' and a value, or several joined by '+'.";
            string text = NotBlank(value, name);
            if (text.AsSpan().IndexOfAny("\r\n\0") >= 0)
            {
                throw new ArgumentException("Must not contain CR, LF or NUL.", name);
            }

            int start = 0; // of the current part
            int equals = -1; // its first unescaped '=', or -1
            for (int i = 0; i <= text.Length; i++)
            {
                char c = i < text.Length ? text[i] : '+'; // the end closes the last part
                switch (c)
                {
                    case '\\':
                        if (i + 1 >= text.Length)
                        {
                            throw new ArgumentException("Must not end with an unescaped '\\'; write a '\\' in the value as \\\\.", name);
                        }

                        i++; // the escaped character (or the first of two hex digits) is part of the value
                        break;
                    case '=' when equals < 0:
                        equals = i;
                        break;
                    case ',' or ';':
                        throw new ArgumentException("Must be one RDN (like cn=jane), not a DN; escape a ',' in the value as \\,.", name);
                    case '+':
                        if (equals < 0 || !IsAttributeType(text.AsSpan(start, equals - start)) || text.AsSpan(equals + 1, i - equals - 1).IsWhiteSpace())
                        {
                            throw new ArgumentException(Expected, name);
                        }

                        start = i + 1;
                        equals = -1;
                        break;
                }
            }
            return text;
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