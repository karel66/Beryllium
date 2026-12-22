using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Tests
{
    public sealed class DnTests
    {
        [Theory]
        [InlineData("CN=jdoe, OU=Users,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, true)]
        [InlineData("ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, true)]
        [InlineData("cn=jdoe,ou=groups,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, false)]
        [InlineData("cn=x,ou=xusers,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, false)] // suffix must end at an RDN boundary
        [InlineData(@"cn=x\,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, false)] // escaped comma is inside cn, not an RDN separator
        [InlineData(@"cn=x\\,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, true)] // escaped backslash before real RDN separator
        [InlineData(@"cn=test\ ,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.OneLevel, true)] // escaped trailing space does not escape the comma
        [InlineData(@"cn=test\20,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.OneLevel, true)]
        [InlineData("cn=a,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.OneLevel, true)]
        [InlineData("cn=a,ou=sub,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.OneLevel, false)]
        [InlineData("ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Base, true)]
        [InlineData("cn=a,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Base, false)]
        public void IsInScope(string dn, string baseDn, SearchScope scope, bool expected) =>
            Assert.Equal(expected, DN.IsInScope(dn, baseDn, scope));

        [Fact]
        public void Parent_and_FirstRdn_preserve_escaped_commas_and_trailing_spaces()
        {
            Assert.Equal("ou=users,o=xiam", DN.Parent(@"cn=Doe\, John,ou=users,o=xiam"));
            Assert.Equal("ou=users,o=xiam", DN.Parent(@"cn=test\ ,ou=users,o=xiam"));
            Assert.Equal(@"cn=test\ ", DN.FirstRdn(@"cn=test\ ,ou=users,o=xiam"));
        }

        [Fact]
        public void Parent_of_a_single_rdn_is_null() =>
            Assert.Null(DN.Parent("o=xiam"));

        [Fact]
        public void Comparer_ignores_case_and_spaces_around_separators_and_normalizes_escapes()
        {
            Assert.True(DN.Comparer.Equals("cn=A , o=B", "CN=a,O=b"));
            Assert.Equal(DN.Comparer.GetHashCode("cn=A , o=B"), DN.Comparer.GetHashCode("CN=a,O=b"));

            // Multi-valued RDNs (+) are order- and space-insensitive.
            Assert.True(DN.Comparer.Equals("cn = John + uid = jdoe , ou = users , o = xiam", "UID=JDOE+CN=john,ou=users,o=xiam"));
            Assert.Equal(
                DN.Comparer.GetHashCode("cn = John + uid = jdoe , ou = users , o = xiam"),
                DN.Comparer.GetHashCode("UID=JDOE+CN=john,ou=users,o=xiam"));

            // Hex escapes (\2C, \20, UTF-8 bytes) match backslash/literal forms, while escaped trailing space differs from unescaped.
            Assert.True(DN.Comparer.Equals(@"cn=Doe\, John,o=xiam", @"CN=doe\2c john,O=xiam"));
            Assert.True(DN.Comparer.Equals(@"cn=test\ ,o=xiam", @"cn=test\20,o=xiam"));
            Assert.False(DN.Comparer.Equals(@"cn=test\ ,o=xiam", "cn=test,o=xiam"));
        }

        [Theory]
        [InlineData(@"cn=\4Bx", "cn=kx")] // a hex escape, in either case
        [InlineData(@"cn=\4bx", "cn=kx")]
        [InlineData(@"cn=\C3\84", "cn=\u00e4")] // two escapes, one character
        [InlineData(@"cn=\FFx", @"cn=\ffx")] // not UTF-8: stays escaped
        [InlineData(@"cn=\4gx", "cn=4gx")] // not hex: an escaped character
        [InlineData(@"cn=\g4x", "cn=g4x")]
        [InlineData(@"cn=\+4", @"cn=\+4")]
        [InlineData(@"cn=a\4", "cn=a4")] // cut short
        [InlineData("cn=\\4\0", @"cn=4\00")]
        [InlineData(@"cn=\ ", @"cn=\ ")] // a space at the end stays escaped, once
        [InlineData(@"cn=x\ ", @"cn=x\ ")]
        [InlineData(@"cn=x\20", @"cn=x\ ")]
        [InlineData(@"cn=x\\\ ", @"cn=x\\\ ")] // after an escaped backslash
        [InlineData(@"cn=x\\ ", @"cn=x\\")]
        public void Normalize_handles_escapes(string dn, string expected) => Assert.Equal(expected, DN.Normalize(dn));

        [Theory]
        [InlineData("cn=jdoe,o=xiam", true)]
        [InlineData("cn=jane.doe,ou=users,o=xiam", true)]
        [InlineData("cn=jane.doe", true)]
        [InlineData("o=xiam", true)]
        [InlineData(@"cn=Doe\, John + uid=jdoe , 2.5.4.10 = xiam", true)]
        [InlineData("cn=a=b,o=xiam", true)]
        [InlineData(@"cn=x\ ,o=xiam", true)]
        [InlineData(@"\XIAM\xiam\users\jdoe", false)]
        [InlineData(".CN=a1.OU=accounts.O=sys", false)]
        [InlineData("CN=a1.OU=accounts.O=sys", false)]
        [InlineData("jdoe.users.xiam", false)]
        [InlineData("ou=users,org", false)]
        [InlineData("ou=users,", false)]
        [InlineData("ou=users,,o=xiam", false)]
        [InlineData("=org", false)]
        [InlineData("ou=,o=xiam", false)]
        [InlineData("cn=x+,o=xiam", false)]
        [InlineData(@"o=xiam\", false)]
        [InlineData("", false)]
        public void LooksLikeLdapDn(string name, bool expected) =>
            Assert.Equal(expected, DN.LooksLikeLdapDn(name));

        [Theory]
        [InlineData("  o=org  ", "o=org")]
        [InlineData(@"o=org\  ", @"o=org\ ")]
        [InlineData("o=org\\\r\n", @"o=org\")]
        public void Trim_keeps_only_an_escaped_space(string dn, string expected) => Assert.Equal(expected, DN.Trim(dn));
    }
}