using System.Net.Sockets;

using Beryllium.Ldap;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class LdapErrorsTests
    {
        [Theory]
        [InlineData(LdapException.ServerDown, true, true)]
        [InlineData(LdapException.ConnectError, true, true)]
        [InlineData(LdapException.LdapTimeout, true, true)]
        [InlineData(LdapException.Busy, false, true)]
        [InlineData(LdapException.Unavailable, false, true)]
        [InlineData(LdapException.InvalidCredentials, false, false)] // trying again could lock the account
        [InlineData(LdapException.NoSuchObject, false, false)]
        public void An_LDAP_error_is_judged_by_its_result_code(int resultCode, bool connection, bool transient)
        {
            LdapException ex = FakeLdap.Error(resultCode);

            Assert.Equal((connection, transient), (LdapErrors.IsConnectionError(ex), LdapErrors.IsTransient(ex)));
        }

        public static TheoryData<Exception, bool> OtherErrors => new()
        {
            { new IOException("reset"), true },
            { new SocketException((int)SocketError.ConnectionReset), true },
            { new ObjectDisposedException("connection"), true },
            { new InvalidOperationException("a bug"), false },
        };

        [Theory]
        [MemberData(nameof(OtherErrors), DisableDiscoveryEnumeration = true)]
        public void Transport_errors_are_the_connections_and_worth_a_retry(Exception ex, bool expected)
        {
            Assert.Equal((expected, expected), (LdapErrors.IsConnectionError(ex), LdapErrors.IsTransient(ex)));
        }

        [Fact]
        public void An_LDAP_error_is_described_with_its_code_and_the_servers_message_if_any()
        {
            LdapException silent = new("no answer", LdapException.LdapTimeout, "");

            Assert.StartsWith("51 ", LdapErrors.Describe(FakeLdap.Error(LdapException.Busy)));
            Assert.EndsWith(" (fake server message)", LdapErrors.Describe(FakeLdap.Error(LdapException.Busy)));
            Assert.Equal($"85 {silent.Message}", LdapErrors.Describe(silent));
            Assert.Equal("reset", LdapErrors.Describe(new IOException("reset")));
        }
    }
}