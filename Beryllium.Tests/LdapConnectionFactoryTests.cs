using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>
    /// Opening a connection for the monitor: a server that accepts the TCP connection and then never
    /// answers must not hang the session start.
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
        public async Task A_keep_alive_without_an_answer_ends_the_event_stream()
        {
            BerylliumOptions options = new()
            {
                Host = "127.0.0.1",
                Port = ((IPEndPoint)this._silent.LocalEndpoint).Port,
                UseSsl = false,
                ConnectTimeoutSeconds = 1,
                KeepAliveSeconds = 1,
            };
            Channel<EdirEvent> events = Channel.CreateUnbounded<EdirEvent>();
            await using EdirEventStream stream = new(options, new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance), NullLogger.Instance);
            // The Monitor Events request is only sent here (its answers come later as a stream), so the silent server lets it start.
            await stream.StartAsync(events.Writer, TestContext.Current.CancellationToken);

            // The keep-alive read is limited to 10 s at least; the stream ends with an error so the monitor reconnects.
            await Assert.ThrowsAsync<IOException>(() => events.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Keep_alive_and_limited_steps_use_the_injected_clock()
        {
            FakeTimeProvider time = new();
            BerylliumOptions options = new()
            {
                Host = "127.0.0.1",
                Port = ((IPEndPoint)this._silent.LocalEndpoint).Port,
                UseSsl = false,
                ConnectTimeoutSeconds = 300,
                KeepAliveSeconds = 600,
            };
            Channel<EdirEvent> events = Channel.CreateUnbounded<EdirEvent>();
            await using EdirEventStream stream = new(options, new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance, time),
                NullLogger.Instance, time);
            await stream.StartAsync(events.Writer, TestContext.Current.CancellationToken);

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (!events.Reader.Completion.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(10, TestContext.Current.CancellationToken);
                time.Advance(TimeSpan.FromMinutes(10));
            }

            await Assert.ThrowsAsync<IOException>(() => events.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task A_step_with_a_result_returns_it()
        {
            using LdapConnection connection = new();

            string result = await LdapConnectionFactory.Limited(static _ => Task.FromResult("done"), connection, TimeSpan.FromSeconds(5), "test",
                TestContext.Current.CancellationToken);

            Assert.Equal("done", result);
        }

        [Fact]
        public async Task A_step_that_times_out_has_its_token_cancelled()
        {
            using LdapConnection connection = new();
            TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);

            await Assert.ThrowsAsync<LdapException>(() => LdapConnectionFactory.Limited(async token =>
            {
                using CancellationTokenRegistration registration = token.Register(cancelled.SetResult);
                await Task.Delay(Timeout.Infinite, token);
            }, connection, TimeSpan.FromMilliseconds(50), "test", TestContext.Current.CancellationToken));

            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task An_event_stream_can_be_closed_twice()
        {
            BerylliumOptions options = new()
            {
                Host = "127.0.0.1",
                Port = ((IPEndPoint)this._silent.LocalEndpoint).Port,
                UseSsl = false,
            };
            EdirEventStream stream = new(options, new LdapConnectionFactory(options, NullLogger<LdapConnectionFactory>.Instance), NullLogger.Instance);
            Channel<EdirEvent> events = Channel.CreateUnbounded<EdirEvent>();
            await stream.StartAsync(events.Writer, TestContext.Current.CancellationToken);

            await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4), TestContext.Current.CancellationToken);
            await stream.DisposeAsync();

            await events.Reader.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // without an error
        }

        [Theory]
        [InlineData("1.3.6.1.4.1.1466.20036")] // notice of disconnection
        [InlineData(EdirEvents.MonitorEventsResponseOid)]
        [InlineData(null)]
        public void The_end_of_the_event_stream_is_reported_with_its_result_whatever_else_the_response_holds(string? oid)
        {
            LdapException ex = EdirEventStream.StreamEnded(oid, [0x04, 0x7F, 0x01], LdapException.Unavailable, "shutting down");

            Assert.Equal(LdapException.Unavailable, ex.ResultCode);
            Assert.Contains("shutting down", ex.LdapErrorMessage);
            Assert.Contains("eDirectory ended the event stream", ex.ToString());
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

        [Fact]
        public async Task A_DN_without_a_password_is_never_bound_anonymously()
        {
            BerylliumOptions options = new() { Host = "localhost" };
            LdapConnectionFactory factory = new(options, NullLogger<LdapConnectionFactory>.Instance);

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                factory.CreateBoundConnectionAsync("cn=a1,ou=accounts,o=x", "", TestContext.Current.CancellationToken));
            Assert.Contains("No password configured for cn=a1,ou=accounts,o=x", ex.Message);
        }
    }
}