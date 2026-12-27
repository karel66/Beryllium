using Beryllium.Ldap;
using Beryllium.Monitoring;

namespace Beryllium.Tests
{
    public sealed class LoopbackTests
    {
        private const string Account = "cn=sync-users,ou=services,o=xiam";

        [Theory]
        [InlineData(Account, true)]
        [InlineData("CN=Sync-Users, OU=Services, O=XIAM", true)] // case and spaces do not matter
        [InlineData("cn=admin,ou=services,o=xiam", false)]
        [InlineData("cn=sync-users,ou=other,o=xiam", false)]
        [InlineData(null, false)]
        [InlineData("", false)]
        public void Changes_by_the_writer_account_are_recognised(string? perpetrator, bool own) =>
            Assert.Equal(own, EventDispatcher.IsWriterChange(DN.Normalize(Account), perpetrator));

        [Fact]
        public void Without_a_writer_account_nothing_is_skipped() => Assert.False(EventDispatcher.IsWriterChange(null, Account));
    }
}