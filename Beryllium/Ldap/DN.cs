using System.Text;

using Beryllium.Options;

namespace Beryllium.Ldap
{
    /// <summary>DN helpers: normalization for comparison, parent lookup and scope checks.</summary>
    public static class DN
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

        /// <summary>Characters of a hex escape: <c>\2c</c>.</summary>
        private const int HexEscapeLength = 3;

        /// <summary>Case-insensitive comparer that ignores insignificant spaces around ',', '=' and '+'.</summary>
        public static readonly IEqualityComparer<string> Comparer = new DnComparer();

        public static string Normalize(string dn)
        {
            StringBuilder sb = new(dn.Length);
            foreach (string rdn in SplitUnescaped(dn, ','))
            {
                if (sb.Length > 0)
                {
                    _ = sb.Append(',');
                }

                NormalizeRdn(rdn, sb);
            }
            return sb.ToString();
        }

        public static string? Parent(string dn)
        {
            int comma = FirstUnescaped(dn, ',');
            return comma < 0 ? null : TrimUnescapedSpaces(dn.AsSpan(comma + 1)).ToString();
        }

        public static string FirstRdn(string dn)
        {
            int comma = FirstUnescaped(dn, ',');
            return TrimUnescapedSpaces(comma < 0 ? dn.AsSpan() : dn.AsSpan(0, comma)).ToString();
        }

        public static bool IsInScope(string dn, string baseDn, SearchScope scope)
        {
            string entry = Normalize(dn), root = Normalize(baseDn);
            return scope switch
            {
                SearchScope.Base => entry == root,
                SearchScope.OneLevel => Parent(entry) == root,
                _ => entry == root
                     || (entry.Length > root.Length
                         && entry[entry.Length - root.Length - 1] == ','
                         && !IsEscaped(entry, entry.Length - root.Length - 1)
                         && entry.AsSpan(entry.Length - root.Length).SequenceEqual(root)),
            };
        }

        /// <summary>
        /// <paramref name="dn"/> without whitespace around it, but with a space at the end that is escaped
        /// (<c>o=org\ </c>): that one is part of the name.
        /// </summary>
        public static string Trim(string dn)
        {
            string start = dn.TrimStart();
            string trimmed = start.TrimEnd();
            return trimmed.Length < start.Length && start[trimmed.Length] == ' ' && IsEscaped(trimmed, trimmed.Length) ? start[..(trimmed.Length + 1)] : trimmed;
        }

        /// <summary>
        /// True for LDAP-style names (cn=x,o=y), where every part has a type and a value; false for NDS backslash or dotted
        /// names, also typed ones (.CN=x.O=y or CN=x.O=y), and for malformed DNs. Dots in values are fine (cn=jane.doe,o=y).
        /// </summary>
        public static bool LooksLikeLdapDn(string dn)
        {
            if (IsEscaped(dn, dn.Length))
            {
                return false; // nothing follows the last backslash
            }
            string[] rdns = [.. SplitUnescaped(dn, ',')];
            return rdns.All(static rdn => SplitUnescaped(rdn, '+').All(IsAva)) && !(rdns.Length == 1 && HasTypedDottedPart(dn));
        }

        /// <summary>type=value: a type of letters, digits, '-' and, in an OID, '.'; and a value that is not empty.</summary>
        private static bool IsAva(string ava)
        {
            int equals = FirstUnescaped(ava, '=');
            if (equals < 0)
            {
                return false;
            }
            ReadOnlySpan<char> type = ava.AsSpan(0, equals).Trim();
            if (type.IsEmpty || !char.IsAsciiLetterOrDigit(type[0]) || ava.AsSpan(equals + 1).Trim().IsEmpty)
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

        /// <summary>Whether ".type=" follows the first value, as in CN=a1.OU=accounts.O=sys.</summary>
        private static bool HasTypedDottedPart(string dn)
        {
            for (int i = dn.IndexOf('=') + 1; i < dn.Length; i++)
            {
                if (dn[i] != '=' || IsEscaped(dn, i))
                {
                    continue;
                }
                int typeStart = i;
                while (char.IsAsciiLetter(dn[typeStart - 1]))
                {
                    typeStart--;
                }
                if (typeStart < i && dn[typeStart - 1] == '.')
                {
                    return true;
                }
            }
            return false;
        }

        private static void NormalizeRdn(string rdn, StringBuilder sb)
        {
            if (FirstUnescaped(rdn, '+') < 0)
            {
                _ = sb.Append(NormalizeAva(rdn));
                return;
            }
            IOrderedEnumerable<string> avas = SplitUnescaped(rdn, '+').Select(NormalizeAva).OrderBy(a => a, StringComparer.Ordinal);
            _ = sb.AppendJoin('+', avas);
        }

        private static string NormalizeAva(string ava)
        {
            ReadOnlySpan<char> trimmed = TrimUnescapedSpaces(ava);
            int equals = FirstUnescaped(trimmed, '=');
            if (equals < 0)
            {
                return trimmed.ToString().ToLowerInvariant();
            }

            string type = TrimUnescapedSpaces(trimmed[..equals]).ToString().ToLowerInvariant();
            ReadOnlySpan<char> rawValue = TrimUnescapedSpaces(trimmed[(equals + 1)..]);
            return rawValue.StartsWith('#') ? $"{type}={rawValue.ToString().ToLowerInvariant()}" : $"{type}={CanonicalizeValue(rawValue)}";
        }

        private static string CanonicalizeValue(ReadOnlySpan<char> raw)
        {
            StringBuilder sb = new(raw.Length);
            while (!raw.IsEmpty)
            {
                raw = raw[AppendNext(sb, raw)..];
            }
            if (sb.Length > 0 && sb[^1] == ' ' && !IsEscaped(sb, sb.Length - 1))
            {
                _ = sb.Insert(sb.Length - 1, '\\');
            }

            return sb.ToString();
        }

        /// <summary>
        /// Appends what <paramref name="rest"/> starts with in canonical form: a character, an escaped character
        /// (<c>\,</c>) or a run of hex escapes (<c>\c3\a4</c>), decoded together because one UTF-8 character may take
        /// several. Returns how many characters of <paramref name="rest"/> that was.
        /// </summary>
        private static int AppendNext(StringBuilder sb, ReadOnlySpan<char> rest)
        {
            if (rest[0] != '\\' || rest.Length == 1)
            {
                AppendCanonicalChar(sb, char.ToLowerInvariant(rest[0]));
                return 1;
            }

            byte[] escapedBytes = LeadingHexEscapes(rest);
            if (escapedBytes.Length > 0)
            {
                AppendDecoded(sb, escapedBytes);
                return escapedBytes.Length * HexEscapeLength;
            }

            AppendCanonicalChar(sb, char.ToLowerInvariant(rest[1]));
            return 2;
        }

        /// <summary>The bytes of the hex escapes <paramref name="text"/> starts with; empty when it starts with none.</summary>
        private static byte[] LeadingHexEscapes(ReadOnlySpan<char> text)
        {
            List<byte> bytes = [];
            while (text.Length >= HexEscapeLength && text[0] == '\\' && TryParseHexByte(text[1], text[2], out byte value))
            {
                bytes.Add(value);
                text = text[HexEscapeLength..];
            }
            return [.. bytes];
        }

        /// <summary>Appends the text the bytes are in UTF-8, or their hex escapes when they are not valid UTF-8.</summary>
        private static void AppendDecoded(StringBuilder sb, byte[] bytes)
        {
            try
            {
                foreach (char decoded in StrictUtf8.GetString(bytes))
                {
                    AppendCanonicalChar(sb, char.ToLowerInvariant(decoded));
                }
            }
            catch (DecoderFallbackException)
            {
                foreach (byte b in bytes)
                {
                    _ = sb.Append('\\').Append(b.ToString("x2"));
                }
            }
        }

        private static void AppendCanonicalChar(StringBuilder sb, char c)
        {
            if (c is ',' or '+' or '\\' or '=' or ';' or '<' or '>' or '"' || (sb.Length == 0 && c is ' ' or '#'))
            {
                _ = sb.Append('\\').Append(c);
            }
            else
            {
                _ = c is < (char)0x20 or (char)0x7F ? sb.Append('\\').Append(((int)c).ToString("x2")) : sb.Append(c);
            }
        }

        private static bool TryParseHexByte(char highDigit, char lowDigit, out byte value)
        {
            int high = HexValue(highDigit);
            int low = HexValue(lowDigit);
            if (high < 0 || low < 0)
            {
                value = 0;
                return false;
            }
            value = (byte)((high << 4) | low);
            return true;
        }

        private static int HexValue(char c) => c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => -1,
        };

        private static ReadOnlySpan<char> TrimUnescapedSpaces(ReadOnlySpan<char> s)
        {
            int start = 0;
            while (start < s.Length && s[start] == ' ')
            {
                start++;
            }

            int end = s.Length;
            while (end > start && s[end - 1] == ' ' && !IsEscaped(s, end - 1))
            {
                end--;
            }

            return s[start..end];
        }

        private static bool IsEscaped(ReadOnlySpan<char> s, int index)
        {
            int backslashes = 0;
            for (int i = index - 1; i >= 0 && s[i] == '\\'; i--)
            {
                backslashes++;
            }

            return (backslashes & 1) != 0;
        }

        private static bool IsEscaped(StringBuilder sb, int index)
        {
            int backslashes = 0;
            for (int i = index - 1; i >= 0 && sb[i] == '\\'; i--)
            {
                backslashes++;
            }

            return (backslashes & 1) != 0;
        }

        private static IEnumerable<string> SplitUnescaped(string s, char delimiter)
        {
            int start = 0;
            int length;
            while ((length = FirstUnescaped(s.AsSpan(start), delimiter)) >= 0)
            {
                yield return s.Substring(start, length);
                start += length + 1;
            }
            yield return s[start..];
        }

        private static int FirstUnescaped(ReadOnlySpan<char> s, char delimiter)
        {
            bool escaped = false;
            for (int i = 0; i < s.Length; i++)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (s[i] == '\\')
                {
                    escaped = true;
                }
                else if (s[i] == delimiter)
                {
                    return i;
                }
            }
            return -1;
        }

        private sealed class DnComparer : IEqualityComparer<string>
        {
            public bool Equals(string? x, string? y) =>
                x is null || y is null ? x == y : string.Equals(Normalize(x), Normalize(y), StringComparison.Ordinal);

            public int GetHashCode(string obj) => Normalize(obj).GetHashCode(StringComparison.Ordinal);
        }
    }
}