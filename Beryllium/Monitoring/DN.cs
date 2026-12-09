using System.Text;
using Beryllium.Options;

namespace Beryllium.Monitoring;

/// <summary>DN helpers: normalization for comparison, parent lookup and scope checks.</summary>
public static class DN
{
    /// <summary>Case-insensitive comparer that ignores insignificant spaces around ',', '=' and '+'.</summary>
    public static readonly IEqualityComparer<string> Comparer = new DnComparer();

    public static string Normalize(string dn)
    {
        var sb = new StringBuilder(dn.Length);
        foreach (string part in SplitRdns(dn))
        {
            if (sb.Length > 0) sb.Append(',');
            int eq = part.IndexOf('=');
            sb.Append(eq < 0
                ? part.Trim()
                : part[..eq].Trim() + "=" + part[(eq + 1)..].Trim());
        }
        return sb.ToString().ToLowerInvariant();
    }

    public static string? Parent(string dn)
    {
        int comma = FirstUnescapedComma(dn);
        return comma < 0 ? null : dn[(comma + 1)..].Trim();
    }

    public static string FirstRdn(string dn)
    {
        int comma = FirstUnescapedComma(dn);
        return comma < 0 ? dn.Trim() : dn[..comma].Trim();
    }

    public static bool IsInScope(string dn, string baseDn, SearchScope scope)
    {
        string entry = Normalize(dn), root = Normalize(baseDn);
        return scope switch
        {
            SearchScope.Base => entry == root,
            SearchScope.OneLevel => Parent(entry) == root,
            _ => entry == root || entry.EndsWith("," + root, StringComparison.Ordinal),
        };
    }

    /// <summary>True for LDAP-style names (cn=x,o=y); false for NDS backslash or dotted names.</summary>
    public static bool LooksLikeLdapDn(string dn) => dn.Contains('=') && !dn.StartsWith('\\');

    private static IEnumerable<string> SplitRdns(string dn)
    {
        int start = 0;
        for (int i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\') { i++; continue; }
            if (dn[i] == ',') { yield return dn[start..i]; start = i + 1; }
        }
        yield return dn[start..];
    }

    private static int FirstUnescapedComma(string dn)
    {
        for (int i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\') { i++; continue; }
            if (dn[i] == ',') return i;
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
