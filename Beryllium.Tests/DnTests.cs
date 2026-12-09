using Beryllium.Monitoring;
using Beryllium.Options;

namespace Beryllium.Tests;

public class DnTests
{
    [Theory]
    [InlineData("CN=jdoe, OU=Users,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, true)]
    [InlineData("ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, true)]
    [InlineData("cn=jdoe,ou=groups,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, false)]
    [InlineData("cn=x,ou=xusers,o=xiam", "ou=users,o=xiam", SearchScope.Subtree, false)] // suffix must end at an RDN boundary
    [InlineData("cn=a,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.OneLevel, true)]
    [InlineData("cn=a,ou=sub,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.OneLevel, false)]
    [InlineData("ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Base, true)]
    [InlineData("cn=a,ou=users,o=xiam", "ou=users,o=xiam", SearchScope.Base, false)]
    public void IsInScope(string dn, string baseDn, SearchScope scope, bool expected) =>
        Assert.Equal(expected, DN.IsInScope(dn, baseDn, scope));

    [Fact]
    public void Parent_skips_escaped_commas() =>
        Assert.Equal("ou=users,o=xiam", DN.Parent(@"cn=Doe\, John,ou=users,o=xiam"));

    [Fact]
    public void Parent_of_a_single_rdn_is_null() =>
        Assert.Null(DN.Parent("o=xiam"));

    [Fact]
    public void Comparer_ignores_case_and_spaces_around_separators()
    {
        Assert.True(DN.Comparer.Equals("cn=A , o=B", "CN=a,O=b"));
        Assert.Equal(DN.Comparer.GetHashCode("cn=A , o=B"), DN.Comparer.GetHashCode("CN=a,O=b"));
    }

    [Theory]
    [InlineData("cn=jdoe,o=xiam", true)]
    [InlineData(@"\XIAM\xiam\users\jdoe", false)]
    public void LooksLikeLdapDn(string name, bool expected) =>
        Assert.Equal(expected, DN.LooksLikeLdapDn(name));
}
