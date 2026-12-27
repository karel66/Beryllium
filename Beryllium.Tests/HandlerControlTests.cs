using System.Text.Json.Nodes;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Beryllium.Tests
{
    /// <summary>Pausing and resuming the handlers of all drivers, with real handler files and a settings file that changes meanwhile.</summary>
    public sealed class HandlerControlTests : IAsyncDisposable
    {
        private const string Echo = "Beryllium.Tests.Plugin.EchoHandler";
        private const string Marking = "Beryllium.Tests.Plugin.MarkingHandler";
        private const string Reading = "Beryllium.Tests.Plugin.ReadingHandler";
        private const string Hanging = "Beryllium.Tests.Plugin.HangingHandler";
        private const string Lingering = "Beryllium.Tests.Plugin.LingeringHandler";

        private readonly PluginCopy _plugin = new();
        private readonly PluginCopy _other = new();
        private readonly string _until;
        private ServiceFolder? _folder;
        private IHost? _host;

        public HandlerControlTests() => this._until = Path.Combine(this._other.Folder, "until");

        public async ValueTask DisposeAsync()
        {
            File.Delete(this._until); // whatever failed: a handler that waits for it ends, and lets go of its file
            if (this._host is not null)
            {
                _ = await this._host.Services.GetRequiredService<HandlerControl>().PauseAsync(); // disposes the handlers
                _ = this._host.Services.GetRequiredService<HandlerAssemblyLoader>().Unload(); // when that was refused
                this._host.Dispose();
                this._host = null;
            }
            this._folder?.Dispose();
            this._plugin.Dispose();
            this._other.Dispose();
        }

        /// <summary>The service with these drivers, their handlers created as the monitor does it.</summary>
        private (HandlerControl Control, List<IDriverHandler> Handlers) Start(params JsonObject[] drivers)
        {
            this._folder = new ServiceFolder(drivers);
            this._host = this._folder.Build();
            HandlerControl control = this._host.Services.GetRequiredService<HandlerControl>();
            Assert.Same(control, this._host.Services.GetRequiredService<IDriverHandlerFactory>());
            return (control, [.. this._host.Services.GetRequiredService<BerylliumOptions>().Drivers.Select(control.Create)]);
        }

        private static async Task HandleAsync(IDriverHandler handler) =>
            await handler.HandleAsync(new DirectoryChangeEvent("users", DirectoryChangeType.Add, "cn=a,ou=users,o=x", null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() },
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        [Fact]
        public async Task A_pause_unloads_every_assembly_and_names_it()
        {
            (HandlerControl control, List<IDriverHandler> handlers) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            await HandleAsync(handlers[0]);

            ControlResult result = await control.PauseAsync();

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(result.Lines, l => l.StartsWith(this._plugin.Assembly + ": unloaded", StringComparison.Ordinal));
            Assert.Contains(result.Lines, l => l.StartsWith(this._other.Assembly + ": unloaded", StringComparison.Ordinal));
            this._plugin.Replace();
            this._other.Replace();
        }

        [Fact]
        public async Task An_assembly_that_stays_loaded_is_reported_until_it_is_gone()
        {
            await File.WriteAllTextAsync(this._until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Lingering, ("Until", this._until)));
            control.UnloadTimeout = TimeSpan.FromMilliseconds(300);

            ControlResult first = await control.PauseAsync();
            ControlResult second = await control.PauseAsync();
            File.Delete(this._until);
            control.UnloadTimeout = TimeSpan.FromSeconds(10);
            ControlResult third = await control.PauseAsync();

            string line = Assert.Single(first.Lines, l => l.StartsWith(this._plugin.Assembly, StringComparison.Ordinal));
            Assert.Contains("still loaded", line);
            Assert.Contains("HandlerAssembly", line);
            Assert.Equal((1, 1, 0), (first.ExitCode, second.ExitCode, third.ExitCode));
            Assert.Equal(first.Lines, second.Lines);
            this._plugin.Replace();
        }

        [Fact]
        public async Task A_resume_uses_the_file_and_the_settings_as_they_are_now()
        {
            string old = Path.Combine(this._other.Folder, "old"), now = Path.Combine(this._other.Folder, "now");
            (HandlerControl control, List<IDriverHandler> handlers) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Marking, ("Disposed", old)));
            Assert.Equal(0, (await control.PauseAsync()).ExitCode);
            Assert.True(File.Exists(old));
            this._plugin.Replace();
            this._folder!.Drivers[0]!["Disposed"] = now;
            this._folder.Save();

            ControlResult result = await control.ResumeAsync();

            Assert.Equal(0, result.ExitCode);
            Assert.Contains(result.Lines, static l => l.Contains(Marking, StringComparison.Ordinal));
            await HandleAsync(handlers[0]);
            Assert.False(File.Exists(now));
            Assert.Equal(0, (await control.PauseAsync()).ExitCode); // and it can be paused again
            Assert.True(File.Exists(now)); // the handler had the new setting
        }

        [Fact]
        public async Task A_driver_can_get_another_class_from_another_file()
        {
            (HandlerControl control, List<IDriverHandler> handlers) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Marking, ("Disposed", Path.Combine(this._other.Folder, "old"))));
            _ = await control.PauseAsync();
            this._folder!.Drivers[0]!["HandlerAssembly"] = this._other.Assembly;
            this._folder.Drivers[0]!["HandlerClass"] = Echo;
            this._folder.Save();

            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);

            Assert.Equal(Echo, handlers[0].Name);
            this._plugin.Replace(); // the old file is not loaded again
        }

        [Fact]
        public async Task A_resume_with_wrong_settings_lists_every_problem_and_stays_paused()
        {
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Drivers[0]!["HandlerClass"] = "No.Such";
            this._folder.Drivers[1]!["Rest"] = new JsonObject { ["Target"] = "idm.example" };
            this._folder.Beryllium["Port"] = 0;
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, static l => l.Contains("Beryllium:Drivers:0:HandlerClass", StringComparison.Ordinal));
            Assert.Contains(refused.Lines, static l => l.Contains("Port", StringComparison.Ordinal));
            Assert.Contains(refused.Lines, static l => l.Contains("Beryllium:Drivers:1:Rest:Target", StringComparison.Ordinal));
            this._plugin.Replace(); // what the check loaded is unloaded again
            this._other.Replace();

            this._folder.Drivers[0]!["HandlerClass"] = Echo;
            this._folder.Drivers[1]!["Rest"]!["Target"] = "https://idm.example";
            this._folder.Beryllium["Port"] = 636;
            this._folder.Save();
            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);
        }

        [Theory]
        [InlineData("{ not JSON")]
        [InlineData("""{ "Beryllium": { "Host": "x", "Port": "many" } }""")]
        public async Task A_file_that_cannot_be_read_refuses_the_resume(string content)
        {
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Echo));
            _ = await control.PauseAsync();
            await File.WriteAllTextAsync(this._folder!.File("config/appsettings.json"), content, TestContext.Current.CancellationToken);

            Assert.Equal(2, (await control.ResumeAsync()).ExitCode);

            this._folder.Save();
            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);
        }

        [Theory]
        [InlineData("{ \"Beryllium\": {\n \"Password\": tSecret1 } }", "line 2")]
        [InlineData("""{ "Beryllium": { "Port": "tSecret1" } }""", "Beryllium:Port")]
        public async Task A_file_that_cannot_be_read_is_reported_without_its_values(string content, string where)
        {
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Echo));
            _ = await control.PauseAsync();
            await File.WriteAllTextAsync(this._folder!.File("config/appsettings.json"), content, TestContext.Current.CancellationToken);

            string answer = string.Join('\n', (await control.ResumeAsync()).Lines);

            Assert.Contains(where, answer);
            Assert.DoesNotContain("Secret1", answer);
        }

        [Fact]
        public async Task A_refused_resume_names_the_files_it_left_locked()
        {
            await File.WriteAllTextAsync(this._until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            control.UnloadTimeout = TimeSpan.FromMilliseconds(300);
            this._folder!.Drivers[0]!["HandlerClass"] = Lingering;
            this._folder.Drivers[0]!["Until"] = this._until;
            this._folder.Drivers[1]!["HandlerClass"] = Marking;
            this._folder.Drivers[1]!["Fail"] = "no licence";
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();
            File.Delete(this._until);
            control.UnloadTimeout = TimeSpan.FromSeconds(10);

            Assert.Contains("still loaded", Assert.Single(refused.Lines, l => l.StartsWith(this._plugin.Assembly, StringComparison.Ordinal)));
            Assert.Equal(0, (await control.PauseAsync()).ExitCode); // so that the files can be deleted
        }

        [Fact]
        public async Task A_resume_whose_second_handler_cannot_be_created_disposes_the_first()
        {
            string first = Path.Combine(this._other.Folder, "first"), second = Path.Combine(this._other.Folder, "second");
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Marking, ("Disposed", first)),
                ServiceFolder.Driver("groups", this._other.Assembly, Marking, ("Disposed", second)));
            _ = await control.PauseAsync();
            File.Delete(first);
            this._folder!.Drivers[1]!["Fail"] = "no licence";
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, static l => l.Contains("groups", StringComparison.Ordinal) && l.Contains("no licence", StringComparison.Ordinal));
            Assert.True(File.Exists(first));
            this._plugin.Replace();
            this._other.Replace();
            _ = this._folder.Drivers[1]!.AsObject().Remove("Fail");
            this._folder.Save();
            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);
        }

        [Fact]
        public async Task A_new_handler_that_fails_to_dispose_is_logged_with_its_driver()
        {
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            JsonNode users = this._folder!.Drivers[0]!, groups = this._folder.Drivers[1]!;
            users["HandlerClass"] = Marking;
            users["Disposed"] = Path.Combine(this._other.Folder, "missing", "file"); // which its Dispose cannot write
            groups["HandlerClass"] = Marking;
            groups["Fail"] = "no licence";
            this._folder.Save();

            Assert.Equal(2, (await control.ResumeAsync()).ExitCode);

            string log = Assert.Single(Directory.GetFiles(this._folder.File("logs")));
            using StreamReader reader = new(new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            Assert.Contains($"[users] {Marking} failed while it was disposed", await reader.ReadToEndAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task A_new_handler_still_being_disposed_is_named_by_its_own_driver()
        {
            await File.WriteAllTextAsync(this._until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            control.DisposeTimeout = control.UnloadTimeout = TimeSpan.FromMilliseconds(300);
            JsonNode users = this._folder!.Drivers[0]!, groups = this._folder.Drivers[1]!;
            users["HandlerClass"] = Marking;
            users["Fail"] = "no licence"; // the first driver has no handler to dispose
            groups["HandlerClass"] = Hanging;
            groups["HangIn"] = "dispose";
            groups["Until"] = this._until;
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.StartsWith("Driver \"groups\"", Assert.Single(refused.Lines, static l => l.Contains("being disposed", StringComparison.Ordinal)));
        }

        [Fact]
        public async Task A_call_that_goes_on_after_the_pause_is_reported()
        {
            await File.WriteAllTextAsync(this._until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Hanging, ("HangIn", "dispose"), ("Until", this._until)),
                ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            control.CallTimeout = control.UnloadTimeout = TimeSpan.FromMilliseconds(300);

            ControlResult first = await control.PauseAsync();
            File.Delete(this._until);
            control.CallTimeout = control.UnloadTimeout = TimeSpan.FromSeconds(10);
            ControlResult second = await control.PauseAsync();

            Assert.StartsWith("Driver \"users\"", Assert.Single(first.Lines, static l => l.Contains("goes on", StringComparison.Ordinal)));
            Assert.Equal((ControlResult.StillLoaded, ControlResult.Done), (first.ExitCode, second.ExitCode));
        }

        [Theory]
        [InlineData("constructor", "did not finish")]
        [InlineData("dispose", "being disposed")]
        public async Task A_new_handler_that_hangs_does_not_block_the_commands(string where, string said)
        {
            await File.WriteAllTextAsync(this._until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            control.CreateTimeout = control.DisposeTimeout = control.UnloadTimeout = TimeSpan.FromMilliseconds(500);
            JsonNode users = this._folder!.Drivers[0]!, groups = this._folder.Drivers[1]!;
            users["HandlerClass"] = Hanging;
            users["HangIn"] = where;
            users["Until"] = this._until;
            groups["HandlerClass"] = Marking;
            groups["Fail"] = "no licence"; // so that the first one is disposed again
            this._folder.Save();

            ControlResult refused = await Task.Run(control.ResumeAsync).WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
            File.Delete(this._until);

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, l => l.Contains("\"users\"", StringComparison.Ordinal) && l.Contains(said, StringComparison.Ordinal));
            control.UnloadTimeout = control.CreateTimeout = TimeSpan.FromSeconds(10);
            Assert.Equal(0, (await control.PauseAsync()).ExitCode); // the late one was disposed when it was done, and nothing keeps it
            users["HandlerClass"] = Echo;
            groups["HandlerClass"] = Echo;
            this._folder.Save();
            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);
        }

        [Fact]
        public async Task Reordered_drivers_keep_their_own_settings()
        {
            (HandlerControl control, List<IDriverHandler> handlers) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo),
                ServiceFolder.Driver("groups", this._other.Assembly, Marking, ("Disposed", Path.Combine(this._other.Folder, "groups"))));
            _ = await control.PauseAsync();
            JsonNode users = this._folder!.Drivers[0]!;
            this._folder.Drivers.RemoveAt(0);
            this._folder.Drivers.Add(users);
            this._folder.Save();

            ControlResult result = await control.ResumeAsync();

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain(result.Lines, static l => l.Contains("restart", StringComparison.Ordinal));
            Assert.Equal([Echo, Marking], handlers.Select(static h => h.Name));
        }

        [Fact]
        public async Task A_driver_gone_from_the_settings_refuses_the_resume()
        {
            (HandlerControl control, _) = Start(
                ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Drivers.RemoveAt(1);
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, static l => l.Contains("\"groups\"", StringComparison.Ordinal) && l.Contains("restart", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_writer_password_added_since_the_start_does_not_count_for_IDirectoryReader()
        {
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Drivers[0]!["HandlerClass"] = Reading;
            this._folder.Beryllium["WriterAccount"] = new JsonObject { ["User"] = "cn=a1,o=x", ["Password"] = ProtectedPassword.Protect("pw", [TestCertificates.Default]) };
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains("IDirectoryReader", Assert.Single(refused.Lines, static l => l.Contains("HandlerClass", StringComparison.Ordinal)));
            Assert.Contains(refused.Lines, static l => l.Contains("restart", StringComparison.Ordinal));
        }

        [Fact]
        public async Task Another_changed_setting_is_named_and_does_not_refuse_the_resume()
        {
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Beryllium["Host"] = "another.test";
            this._folder.Save();

            ControlResult result = await control.ResumeAsync();

            Assert.Equal(0, result.ExitCode);
            Assert.Contains("restart", Assert.Single(result.Lines, static l => l.Contains("Beryllium:Host", StringComparison.Ordinal)));
            Assert.DoesNotContain(result.Lines, static l => l.Contains("another.test", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_resume_without_a_pause_is_refused()
        {
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Echo));

            Assert.Equal(2, (await control.ResumeAsync()).ExitCode);
        }

        [Fact]
        public async Task A_command_before_every_handler_exists_is_refused()
        {
            this._folder = new ServiceFolder(ServiceFolder.Driver("users", this._plugin.Assembly, Echo), ServiceFolder.Driver("groups", this._plugin.Assembly, Echo));
            this._host = this._folder.Build();
            HandlerControl control = this._host.Services.GetRequiredService<HandlerControl>();
            IDriverHandler first = control.Create(this._host.Services.GetRequiredService<BerylliumOptions>().Drivers[0]);

            Assert.Equal(2, (await control.PauseAsync()).ExitCode);

            await HandleAsync(first); // not paused
            _ = control.Create(this._host.Services.GetRequiredService<BerylliumOptions>().Drivers[1]);
            Assert.Equal(0, (await control.PauseAsync()).ExitCode); // once it has started
        }

        [Fact]
        public async Task The_pause_shows_in_the_metrics()
        {
            (HandlerControl control, _) = Start(ServiceFolder.Driver("users", this._plugin.Assembly, Echo));
            using MetricCapture capture = new(this._host!.Services.GetRequiredService<BerylliumMetrics>());

            Assert.Equal(0, capture.Value("beryllium.handlers.paused"));
            _ = await control.PauseAsync();
            Assert.Equal(1, capture.Value("beryllium.handlers.paused"));
            _ = await control.ResumeAsync();
            Assert.Equal(0, capture.Value("beryllium.handlers.paused"));
        }
    }
}