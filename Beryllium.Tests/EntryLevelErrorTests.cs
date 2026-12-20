using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class EntryLevelErrorTests
    {
        [Theory]
        [InlineData(LdapException.InsufficientAccessRights)]
        [InlineData(LdapException.Referral)]
        [InlineData(LdapException.UnwillingToPerform)]
        public void Per_entry_errors_fall_back_to_scope(int code) =>
            Assert.Contains(code, FilterChecker.EntryLevelErrors);

        [Theory]
        [InlineData(LdapException.ServerDown)]
        [InlineData(LdapException.ConnectError)]
        [InlineData(LdapException.LdapTimeout)]
        [InlineData(LdapException.Busy)]
        [InlineData(LdapException.Unavailable)]
        public void Connection_errors_still_end_the_session(int code) =>
            Assert.DoesNotContain(code, FilterChecker.EntryLevelErrors);
    }
}