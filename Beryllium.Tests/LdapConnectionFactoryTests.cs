using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>
    /// Opening a connection for the monitor and the filter checks: a server that accepts the TCP connection and then
    /// never answers must not hang the session start or a check thread.
    /// </summary>
    public sealed class LdapConnectionFactoryTests : IDisposable
    {
        private readonly TcpListener _silent = new(IPAddress.Loopback, 0);
        private readonly List<TcpClient> _accepted = [];

        public LdapConnectionFactoryTests()
        {
            this._silent.Start();
            _ = this.AcceptAsync();
        }

        public void Dispose()
        {
            this._silent.Stop();
            lock (this._accepted)
            {
                foreach (TcpClient client in this._accepted)
                {
                    client.Dispose();
                }
            }
        }

        /// <summary>Accepts connections and never answers.</summary>
        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    TcpClient client = await this._silent.AcceptTcpClientAsync();
                    lock (this._accepted)
                    {
                        this._accepted.Add(client);
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
            }
        }

        private LdapConnectionFactory Factory(bool startTls) => new(new BerylliumOptions
        {
            Host = "127.0.0.1",
            Port = ((IPEndPoint)this._silent.LocalEndpoint).Port,
            UseSsl = false,
            UseStartTls = startTls,
            AllowCleartextBind = true,
            ConnectTimeoutSeconds = 1,
        }, NullLogger<LdapConnectionFactory>.Instance);

        [Fact]
        public async Task A_step_with_a_result_returns_it()
        {
            using LdapConnection connection = new();

            string result = await LdapConnectionFactory.Limited(() => Task.FromResult("done"), connection, TimeSpan.FromSeconds(5), "test",
                TestContext.Current.CancellationToken);

            Assert.Equal("done", result);
        }

        [Fact]
        public async Task A_bind_without_an_answer_times_out()
        {
            Stopwatch watch = Stopwatch.StartNew();

            LdapException ex = await Assert.ThrowsAsync<LdapException>(() =>
                this.Factory(startTls: false).CreateBoundConnectionAsync("cn=monitor,o=x", "secret", TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));

            Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            Assert.Contains("bind", ex.LdapErrorMessage);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task A_starttls_without_an_answer_times_out()
        {
            LdapException ex = await Assert.ThrowsAsync<LdapException>(() =>
                this.Factory(startTls: true).CreateBoundConnectionAsync(null, null, TestContext.Current.CancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));

            Assert.Equal(LdapException.LdapTimeout, ex.ResultCode);
            Assert.Contains("StartTLS", ex.LdapErrorMessage);
        }
    }
}