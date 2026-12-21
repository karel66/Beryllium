using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Integration
{
    /// <summary>
    /// The temporary container ou=beryllium-test-&lt;id&gt; a live test creates its objects in, under
    /// IntegrationTest:TempParentDn (default o=org), with the service's settings and an admin connection to work with.
    /// Declare it first, with <c>await using</c>: it is disposed last, and then deletes the container and everything in it.
    /// </summary>
    internal sealed class LiveContainer : IAsyncDisposable
    {
        private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);

        private LdapConnection? _admin;

        private LiveContainer(IConfiguration config)
        {
            this.Settings = config.GetSection(LiveDirectory.Section);
            this.Options = LiveDirectory.ServiceOptions(config);
            this.Factory = new LdapConnectionFactory(this.Options, NullLogger<LdapConnectionFactory>.Instance);
            this.Root = $"ou=beryllium-test-{this.Id},{LiveDirectory.TempParent(config)}";
        }

        /// <summary>Eight random hex digits, in the container's name and for names of the test's own.</summary>
        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];

        /// <summary>The container's DN.</summary>
        public string Root { get; }

        /// <summary>The IntegrationTest settings.</summary>
        public IConfigurationSection Settings { get; }

        /// <summary>The service's settings; the test sets the filters.</summary>
        public BerylliumOptions Options { get; }

        public LdapConnectionFactory Factory { get; }

        /// <summary>A connection as the monitor's account (Beryllium:Credentials), once the container is created.</summary>
        public LdapConnection Admin => this._admin ?? throw new InvalidOperationException($"Call {nameof(CreateAsync)} first.");

        /// <summary>
        /// Picks the container's name and reads the settings; nothing is written to the directory yet. Skips the test
        /// unless IntegrationTest:Enabled and IntegrationTest:CreateObjects are both true.
        /// </summary>
        public static LiveContainer Prepare(string creates = "Creates and deletes objects")
        {
            IConfigurationRoot config = LiveDirectory.Configuration();
            IConfigurationSection test = config.GetSection(LiveDirectory.Section);
            Assert.SkipUnless(test.GetValue<bool>("Enabled") && test.GetValue<bool>("CreateObjects"),
                $"{creates} in a live eDirectory. Set IntegrationTest__Enabled=true and IntegrationTest__CreateObjects=true to run it.");
            return new LiveContainer(config);
        }

        /// <summary>Connects <see cref="Admin"/> and creates the container.</summary>
        public async Task CreateAsync(CancellationToken ct)
        {
            this._admin = await this.Factory.CreateBoundConnectionAsync(ct);
            await this._admin.AddAsync(new LdapEntry(this.Root,
            [
                new LdapAttribute("objectClass", "organizationalUnit"),
                new LdapAttribute("ou", DN.FirstRdn(this.Root)[3..]),
            ]), ct);
        }

        /// <summary>
        /// Starts <paramref name="monitor"/> and waits until it receives events. Disposing the result stops it; declared
        /// after what the monitor uses, it is stopped before that is disposed and before the container is deleted.
        /// </summary>
        public static async Task<IAsyncDisposable> StartAsync(EventMonitor monitor, CancellationToken ct)
        {
            RunningMonitor running = new(monitor, ct);
            try
            {
                await monitor.Ready.WaitAsync(ReadyTimeout, ct);
                return running;
            }
            catch
            {
                await running.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (this._admin is null)
            {
                return;
            }

            using (this._admin)
            {
                await LiveDirectory.DeleteTreeAsync(this._admin, this.Root, TestContext.Current.TestOutputHelper);
            }
        }

        private sealed class RunningMonitor : IAsyncDisposable
        {
            private readonly CancellationTokenSource _stop;
            private readonly Task _run;

            public RunningMonitor(EventMonitor monitor, CancellationToken ct)
            {
                this._stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                this._run = monitor.RunAsync(this._stop.Token);
            }

            public async ValueTask DisposeAsync()
            {
                using (this._stop)
                {
                    await this._stop.CancelAsync();
                    try
                    {
                        await this._run;
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }
    }
}