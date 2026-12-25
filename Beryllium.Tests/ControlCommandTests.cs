using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

using Beryllium.Commands;
using Beryllium.Handlers;
using Beryllium.Tests.Doubles;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests
{
    /// <summary><c>--pause</c> and <c>--resume</c> over the named pipe, against a server that only notes what it is asked.</summary>
    public sealed class ControlCommandTests : IAsyncDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "beryllium-control-" + Guid.NewGuid().ToString("N"));
        private readonly RecordingLogger<ControlPipeServer> _log = new();
        private readonly List<ControlPipeServer> _servers = [];
        private readonly StringWriter _output = new();
        private readonly StringWriter _error = new();
        private int _pauses;

        private static CancellationToken Ct => TestContext.Current.CancellationToken;

        public async ValueTask DisposeAsync()
        {
            foreach (ControlPipeServer server in this._servers)
            {
                await server.StopAsync(CancellationToken.None);
                server.Dispose();
            }
            this._output.Dispose();
            this._error.Dispose();
        }

        private async Task<ControlPipeServer> ServeAsync(ControlResult answer, Func<Task>? before = null)
        {
            ControlPipeServer server = new(this._folder, new Dictionary<string, Func<Task<ControlResult>>>
            {
                [ControlCommand.PauseName] = async () =>
                {
                    await (before?.Invoke() ?? Task.CompletedTask);
                    _ = Interlocked.Increment(ref this._pauses);
                    return answer;
                },
            }, this._log) { ClientTimeout = TimeSpan.FromSeconds(1) };
            this._servers.Add(server);
            await server.StartAsync(Ct);
            return server;
        }

        /// <summary>The command, on another thread, since it blocks.</summary>
        private Task<int> RunAsync(string name = ControlCommand.PauseName, params string[] args) => RunAsync(this._output, this._error, name, args);

        private Task<int> RunAsync(TextWriter output, TextWriter error, string name = ControlCommand.PauseName, params string[] args)
        {
            IConfiguration settings = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Beryllium:PendingEventsDirectory"] = this._folder }).Build();
            return Task.Run(() => ControlCommand.Run(name, args, output, error, settings), Ct);
        }

        private NamedPipeClientStream Client() => new(".", ControlPipe.NameFor(this._folder), PipeDirection.InOut, PipeOptions.Asynchronous);

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public async Task The_command_prints_the_services_answer_and_returns_its_exit_code(int exitCode)
        {
            _ = await ServeAsync(new ControlResult(exitCode, ["first line\nof two", "täiesti laetud"]));

            Assert.True(exitCode == await RunAsync(), this._error.ToString());

            string expected = $"first line\nof two{Environment.NewLine}täiesti laetud{Environment.NewLine}";
            Assert.Equal((exitCode == 2 ? "" : expected, exitCode == 2 ? expected : ""), (this._output.ToString(), this._error.ToString()));
        }

        [Fact]
        public async Task One_command_after_another_is_answered()
        {
            _ = await ServeAsync(new ControlResult(0, ["done"]));

            Assert.Equal(0, await RunAsync());
            Assert.Equal(0, await RunAsync());
            using StringWriter output = new(), error = new(); // of its own: the two write at the same time
            int[] together = await Task.WhenAll(RunAsync(), RunAsync(output, error)); // the second one waits for its turn
            Assert.Equal([0, 0], together);

            Assert.Equal(4, this._pauses);
        }

        [Fact]
        public async Task A_command_the_service_does_not_know_is_refused()
        {
            _ = await ServeAsync(new ControlResult(0, ["done"]));

            Assert.Equal(2, await RunAsync("--later"));

            Assert.Contains("does not know this command", this._error.ToString());
            Assert.Equal(0, this._pauses);
        }

        [Fact]
        public void A_folder_that_cannot_be_a_path_is_reported()
        {
            IConfiguration settings = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Beryllium:PendingEventsDirectory"] = $@"C:\{new string('a', 40_000)}" }).Build();

            Assert.Equal(2, ControlCommand.Run(ControlCommand.PauseName, [], this._output, this._error, settings));

            Assert.Contains("from the settings", this._error.ToString());
        }

        [Fact]
        public async Task Without_a_running_service_the_command_says_so()
        {
            Assert.Equal(2, await RunAsync());

            Assert.Contains(this._folder, this._error.ToString());
        }

        [Theory]
        [InlineData(ControlCommand.PauseName)]
        [InlineData(ControlCommand.ResumeName)]
        public async Task An_argument_is_refused_with_the_usage(string name)
        {
            _ = await ServeAsync(new ControlResult(0, []));

            Assert.Equal(2, await RunAsync(name, "users"));

            Assert.Contains($"Usage: Beryllium.exe {name}", this._error.ToString());
            Assert.Equal(0, this._pauses);
        }

        [Fact]
        public void The_same_folder_written_differently_has_the_same_pipe()
        {
            string name = ControlPipe.NameFor(Path.Combine(Environment.GetEnvironmentVariable("TEMP")!, "Pending"));

            Assert.Matches("^Beryllium-[0-9A-F]{16}$", name);
            Assert.Equal(name, ControlPipe.NameFor("%TEMP%\\pending\\"));
            Assert.NotEqual(name, ControlPipe.NameFor("%TEMP%\\pending2"));
        }

        [Fact]
        public async Task Only_administrators_the_system_and_the_services_account_may_open_the_pipe()
        {
            _ = await ServeAsync(new ControlResult(0, []));
            await using NamedPipeClientStream client = Client();
            await client.ConnectAsync(5000, Ct);

            AuthorizationRuleCollection rules = client.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier));

            Assert.All(rules.Cast<PipeAccessRule>(), static r => Assert.Equal(AccessControlType.Allow, r.AccessControlType));
            using WindowsIdentity me = WindowsIdentity.GetCurrent();
            Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544", me.User!.Value }.Distinct().Order(),
                rules.Cast<PipeAccessRule>().Select(static r => r.IdentityReference.Value).Distinct().Order());
        }

        [Theory]
        [InlineData("format c:\n")]
        [InlineData("--pause")] // no end of line: waits for the rest until the time is up
        [InlineData("a request that is far longer than any command the service knows about, and then some more of it\n")]
        [InlineData("")]
        public async Task A_client_that_sends_no_command_does_not_block_the_next_one(string request)
        {
            _ = await ServeAsync(new ControlResult(0, ["done"]));
            await using NamedPipeClientStream client = Client();
            await client.ConnectAsync(5000, Ct);
            try
            {
                await client.WriteAsync(System.Text.Encoding.UTF8.GetBytes(request), Ct);
            }
            catch (IOException)
            {
                // Too long: the service hangs up before it is all written.
            }

            Assert.Equal(0, await RunAsync());

            Assert.Equal(1, this._pauses);
        }

        [Fact]
        public async Task A_client_that_leaves_early_does_not_stop_the_pause()
        {
            TaskCompletionSource left = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = await ServeAsync(new ControlResult(0, ["done"]), () =>
            {
                _ = asked.TrySetResult();
                return left.Task;
            });
            await using (NamedPipeClientStream client = Client())
            {
                await client.ConnectAsync(5000, Ct);
                await client.WriteAsync("--pause\n"u8.ToArray(), Ct);
                await asked.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
            }
            left.SetResult();

            Assert.Equal(0, await RunAsync());

            Assert.Equal(2, this._pauses);
        }

        [Fact]
        public async Task A_command_that_fails_is_answered_and_the_next_one_works()
        {
            bool fail = true;
            _ = await ServeAsync(new ControlResult(0, ["done"]), () => fail ? throw new InvalidOperationException("no luck") : Task.CompletedTask);

            Assert.Equal(2, await RunAsync());
            Assert.Contains("no luck", this._error.ToString());
            fail = false;
            Assert.Equal(0, await RunAsync());
        }

        [Fact]
        public async Task A_pipe_name_already_taken_is_logged_and_the_service_runs_on()
        {
            await using NamedPipeServerStream taken = new(ControlPipe.NameFor(this._folder), PipeDirection.InOut, 5);

            ControlPipeServer server = await ServeAsync(new ControlResult(0, []));
            await TaskWait.UntilAsync(() => this._log.Lines.Count > 0);

            Assert.Equal(LogLevel.Warning, Assert.Single(this._log.Lines).Level);
            Assert.False(server.ExecuteTask!.IsCompleted);
        }

        [Fact]
        public async Task The_service_stops_at_once_during_a_command_that_blocks_its_thread()
        {
            TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ControlPipeServer server = await ServeAsync(new ControlResult(0, []), () =>
            {
                entered.SetResult();
                _ = release.Task.Wait(TimeSpan.FromSeconds(30), CancellationToken.None); // as a handler's constructor may
                return Task.CompletedTask;
            });
            Task<int> command = RunAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), Ct);
                await server.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
            }
            finally
            {
                release.SetResult();
            }

            Assert.Equal(2, await command.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        }

        [Fact]
        public async Task An_answer_from_a_process_that_is_not_the_service_is_not_asked_for()
        {
            _ = await ServeAsync(new ControlResult(0, ["unloaded"]));
            IConfiguration settings = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Beryllium:PendingEventsDirectory"] = this._folder }).Build();

            int exitCode = await Task.Run(() => ControlCommand.Run(ControlCommand.PauseName, [], this._output, this._error, settings, new HashSet<SecurityIdentifier>()), Ct);

            Assert.Equal((2, "", 0), (exitCode, this._output.ToString(), this._pauses));
            Assert.Contains("another process", this._error.ToString());
        }

        [Fact]
        public void The_pipes_owner_is_the_service_only_for_accounts_that_can_be_it()
        {
            using WindowsIdentity me = WindowsIdentity.GetCurrent();

            IReadOnlySet<SecurityIdentifier> accounts = ControlPipe.ServiceAccounts();

            // The last one is for a console run. No Windows service runs the tests' own program.
            Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544", me.User!.Value }.Distinct().Order(), accounts.Select(static a => a.Value).Order());
        }

        [Theory]
        [InlineData("\"C:\\Services\\Beryllium\\Beryllium.exe\" --x", "NT AUTHORITY\\NetworkService", true)]
        [InlineData("c:\\services\\beryllium\\beryllium.exe", "NT AUTHORITY\\NetworkService", true)]
        [InlineData("C:\\Services\\Beryllium\\Beryllium.exe.old\\x.exe", "NT AUTHORITY\\NetworkService", false)]
        [InlineData("C:\\Windows\\svchost.exe", "NT AUTHORITY\\NetworkService", false)]
        [InlineData("C:\\Services\\Beryllium\\Beryllium.exe", "no such account anywhere", false)]
        [InlineData("C:\\Services\\Beryllium\\Beryllium.exe", null, false)]
        [InlineData(null, null, false)]
        public void The_account_of_a_Windows_service_that_runs_this_program_is_the_services(string? command, string? account, bool expected)
        {
            SecurityIdentifier networkService = new(WellKnownSidType.NetworkServiceSid, null);

            Assert.Equal(expected, ControlPipe.AccountsOf([(command, account)], "C:\\Services\\Beryllium\\Beryllium.exe").Contains(networkService));
        }

        [Fact]
        public void An_account_that_cannot_be_looked_up_does_not_hide_the_others()
        {
            // Windows' own error for a name this long is not "not mapped"; nor is that of a domain that does not answer.
            Assert.Equal([new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null)],
                ControlPipe.AccountsOf([("x.exe", new string('a', 600)), ("x.exe", "NT AUTHORITY\\NetworkService")], "x.exe"));
        }

        [Fact]
        public void An_account_of_this_computer_is_found_under_its_short_name()
        {
            using WindowsIdentity me = WindowsIdentity.GetCurrent();
            string[] name = me.Name.Split('\\');
            Assert.SkipUnless(name[0].Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase), "The tests run under a domain account.");

            Assert.Equal([me.User!], ControlPipe.AccountsOf([("x.exe", $@".\{name[1]}")], "x.exe"));
        }

        [Fact]
        public async Task Whoever_answers_cannot_act_as_the_administrator_who_asked()
        {
            await using NamedPipeServerStream stranger = new(ControlPipe.NameFor(this._folder), PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Task<int> command = RunAsync();
            await stranger.WaitForConnectionAsync(Ct);
            _ = await stranger.ReadAsync(new byte[64], Ct); // a client can be impersonated only after it was read from

            TokenImpersonationLevel level = TokenImpersonationLevel.None;
            stranger.RunAsClient(() =>
            {
                using WindowsIdentity client = WindowsIdentity.GetCurrent();
                level = client.ImpersonationLevel;
            });
            stranger.Disconnect();

            Assert.Equal(TokenImpersonationLevel.Identification, level);
            Assert.Equal(2, await command);
        }

        [Fact]
        public async Task The_service_stops_at_once_during_a_command()
        {
            TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ControlPipeServer server = await ServeAsync(new ControlResult(0, []), () =>
            {
                entered.SetResult();
                return Task.Delay(Timeout.Infinite);
            });
            Task<int> command = RunAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            await server.StopAsync(Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);

            Assert.Equal(2, await command.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        }
    }
}