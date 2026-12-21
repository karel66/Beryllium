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

        [Theory]
        [InlineData(LdapException.ServerDown, false)]
        [InlineData(LdapException.ConnectError, false)]
        [InlineData(LdapException.LdapTimeout, false)]
        [InlineData(LdapException.Other, false)]
        [InlineData(LdapException.Busy, false)]
        [InlineData(LdapException.Unavailable, false)]
        [InlineData(LdapException.OperationsError, false)]
        [InlineData(LdapException.InvalidCredentials, false)]
        [InlineData(LdapException.ProtocolError, true)]
        [InlineData(LdapException.DecodingError, true)]
        public void Only_failures_that_are_not_about_the_server_count_against_an_event(int code, bool counts) =>
            Assert.Equal(counts, FilterChecker.CountsAgainstEvent(new LdapException("x", code, null)));

        [Fact]
        public void Other_exceptions_count_against_the_event_but_IO_errors_do_not()
        {
            Assert.True(FilterChecker.CountsAgainstEvent(new InvalidOperationException()));
            Assert.False(FilterChecker.CountsAgainstEvent(new IOException()));
            Assert.False(FilterChecker.CountsAgainstEvent(new System.Net.Sockets.SocketException()));
        }
    }
}