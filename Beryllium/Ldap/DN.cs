using System.Runtime.InteropServices;
using System.Text;

using Beryllium.Options;

namespace Beryllium.Ldap
{
    /// <summary>DN helpers: normalization for comparison, parent lookup and scope checks.</summary>
    public static class DN
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

        /// <summary>Case-insensitive comparer that ignores insignificant spaces around ',', '=' and '+'.</summary>
        public static readonly IEqualityComparer<string> Comparer = new DnComparer();

        public static string Normalize(string dn)
        {
            StringBuilder sb = new(dn.Length);
            foreach (string rdn in SplitUnescaped(dn, ','))
            {
                if (sb.Length > 0)
                {
                    sb.Append(',');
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

        /// <summary>True for LDAP-style names (cn=x,o=y); false for NDS backslash or dotted names.</summary>
        public static bool LooksLikeLdapDn(string dn) => dn.Contains('=') && !dn.StartsWith('\\');

        private static void NormalizeRdn(string rdn, StringBuilder sb)
        {
            if (FirstUnescaped(rdn, '+') < 0)
            {
                sb.Append(NormalizeAva(rdn));
                return;
            }
            IOrderedEnumerable<string> avas = SplitUnescaped(rdn, '+').Select(NormalizeAva).OrderBy(a => a, StringComparer.Ordinal);
            sb.AppendJoin('+', avas);
        }

        private static string NormalizeAva(string ava)
        {
            ReadOnlySpan<char> trimmed = TrimUnescapedSpaces(ava);
            int eq = FirstUnescaped(trimmed, '=');
            if (eq < 0)
            {
                return trimmed.ToString().ToLowerInvariant();
            }

            string type = TrimUnescapedSpaces(trimmed[..eq]).ToString().ToLowerInvariant();
            ReadOnlySpan<char> rawValue = TrimUnescapedSpaces(trimmed[(eq + 1)..]);
            if (rawValue.StartsWith('#'))
            {
                return $"{type}={rawValue.ToString().ToLowerInvariant()}";
            }

            return $"{type}={CanonicalizeValue(rawValue)}";
        }

        private static string CanonicalizeValue(ReadOnlySpan<char> raw)
        {
            StringBuilder sb = new(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                if (raw[i] != '\\' || i + 1 >= raw.Length)
                {
                    AppendCanonicalChar(sb, char.ToLowerInvariant(raw[i]));
                    continue;
                }
                if (i + 2 < raw.Length && TryParseHexByte(raw[i + 1], raw[i + 2], out byte firstByte))
                {
                    List<byte> bytes = [firstByte];
                    i += 2;
                    while (i + 3 < raw.Length && raw[i + 1] == '\\' && TryParseHexByte(raw[i + 2], raw[i + 3], out byte nextByte))
                    {
                        bytes.Add(nextByte);
                        i += 3;
                    }
                    Span<byte> span = CollectionsMarshal.AsSpan(bytes);
                    try
                    {
                        foreach (char decoded in StrictUtf8.GetString(span))
                        {
                            AppendCanonicalChar(sb, char.ToLowerInvariant(decoded));
                        }
                    }
                    catch (DecoderFallbackException)
                    {
                        foreach (byte b in span)
                        {
                            sb.Append('\\').Append(b.ToString("x2"));
                        }
                    }
                }
                else
                {
                    i++;
                    AppendCanonicalChar(sb, char.ToLowerInvariant(raw[i]));
                }
            }
            if (sb.Length > 0 && sb[^1] == ' ' && !IsEscaped(sb, sb.Length - 1))
            {
                sb.Insert(sb.Length - 1, '\\');
            }

            return sb.ToString();
        }

        private static void AppendCanonicalChar(StringBuilder sb, char c)
        {
            if (c is ',' or '+' or '\\' or '=' or ';' or '<' or '>' or '"' || (sb.Length == 0 && c is ' ' or '#'))
            {
                sb.Append('\\').Append(c);
            }
            else if (c < 0x20 || c == 0x7F)
            {
                sb.Append('\\').Append(((int)c).ToString("x2"));
            }
            else
            {
                sb.Append(c);
            }
        }

        private static bool TryParseHexByte(char hi, char lo, out byte value)
        {
            int h = HexValue(hi), l = HexValue(lo);
            if (h < 0 || l < 0)
            {
                value = 0;
                return false;
            }
            value = (byte)((h << 4) | l);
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
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\') { i++; continue; }
                if (s[i] == delimiter) { yield return s[start..i]; start = i + 1; }
            }
            yield return s[start..];
        }

        private static int FirstUnescaped(ReadOnlySpan<char> s, char delimiter)
        {
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\') { i++; continue; }
                if (s[i] == delimiter)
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