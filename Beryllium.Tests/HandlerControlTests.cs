using System.Text.Json.Nodes;

using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Beryllium.Tests
{
    /// <summary>Pausing and resuming the handlers of all filters, with real handler files and a settings file that changes meanwhile.</summary>
    public sealed class HandlerControlTests : IDisposable
    {
        private const string Echo = "Beryllium.Tests.Plugin.EchoHandler";
        private const string Marking = "Beryllium.Tests.Plugin.MarkingHandler";
        private const string Reading = "Beryllium.Tests.Plugin.ReadingHandler";
        private const string Hanging = "Beryllium.Tests.Plugin.HangingHandler";
        private const string Lingering = "Beryllium.Tests.Plugin.LingeringHandler";

        private readonly PluginCopy _plugin = new();
        private readonly PluginCopy _other = new();
        private ServiceFolder? _folder;
        private IHost? _host;

        public void Dispose()
        {
            this._host?.Dispose();
            this._folder?.Dispose();
            this._plugin.Dispose();
            this._other.Dispose();
        }

        /// <summary>The service with these filters, their handlers created as the monitor does it.</summary>
        private (HandlerControl Control, List<IFilterHandler> Handlers) Start(params JsonObject[] filters)
        {
            this._folder = new ServiceFolder(filters);
            this._host = this._folder.Build();
            HandlerControl control = this._host.Services.GetRequiredService<HandlerControl>();
            Assert.Same(control, this._host.Services.GetRequiredService<IFilterHandlerFactory>());
            return (control, [.. this._host.Services.GetRequiredService<BerylliumOptions>().Filters.Select(control.Create)]);
        }

        private static async Task HandleAsync(IFilterHandler handler) =>
            await handler.HandleAsync(new DirectoryChangeEvent("users", DirectoryChangeType.Add, "cn=a,ou=users,o=x", null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() },
                TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        [Fact]
        public async Task A_pause_unloads_every_assembly_and_names_it()
        {
            (HandlerControl control, List<IFilterHandler> handlers) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Echo), ServiceFolder.Filter("groups", this._other.Assembly, Echo));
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
            string until = Path.Combine(this._other.Folder, "until");
            await File.WriteAllTextAsync(until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Lingering, ("Until", until)));
            control.UnloadTimeout = TimeSpan.FromMilliseconds(300);

            ControlResult first = await control.PauseAsync();
            ControlResult second = await control.PauseAsync();
            File.Delete(until);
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
            (HandlerControl control, List<IFilterHandler> handlers) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Marking, ("Disposed", old)));
            Assert.Equal(0, (await control.PauseAsync()).ExitCode);
            Assert.True(File.Exists(old));
            this._plugin.Replace();
            this._folder!.Filters[0]!["Disposed"] = now;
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
        public async Task A_filter_can_get_another_class_from_another_file()
        {
            (HandlerControl control, List<IFilterHandler> handlers) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Marking, ("Disposed", Path.Combine(this._other.Folder, "old"))));
            _ = await control.PauseAsync();
            this._folder!.Filters[0]!["HandlerAssembly"] = this._other.Assembly;
            this._folder.Filters[0]!["HandlerClass"] = Echo;
            this._folder.Save();

            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);

            Assert.Equal(Echo, handlers[0].Name);
            this._plugin.Replace(); // the old file is not loaded again
        }

        [Fact]
        public async Task A_resume_with_wrong_settings_lists_every_problem_and_stays_paused()
        {
            (HandlerControl control, _) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Echo), ServiceFolder.Filter("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Filters[0]!["HandlerClass"] = "No.Such";
            this._folder.Beryllium["Port"] = 0;
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, static l => l.Contains("Beryllium:Filters:0:HandlerClass", StringComparison.Ordinal));
            Assert.Contains(refused.Lines, static l => l.Contains("Port", StringComparison.Ordinal));
            this._plugin.Replace(); // what the check loaded is unloaded again
            this._other.Replace();

            this._folder.Filters[0]!["HandlerClass"] = Echo;
            this._folder.Beryllium["Port"] = 636;
            this._folder.Save();
            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);
        }

        [Theory]
        [InlineData("{ not JSON")]
        [InlineData("""{ "Beryllium": { "Host": "x", "Port": "many" } }""")]
        public async Task A_file_that_cannot_be_read_refuses_the_resume(string content)
        {
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Echo));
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
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Echo));
            _ = await control.PauseAsync();
            await File.WriteAllTextAsync(this._folder!.File("config/appsettings.json"), content, TestContext.Current.CancellationToken);

            string answer = string.Join('\n', (await control.ResumeAsync()).Lines);

            Assert.Contains(where, answer);
            Assert.DoesNotContain("Secret1", answer);
        }

        [Fact]
        public async Task A_refused_resume_names_the_files_it_left_locked()
        {
            string until = Path.Combine(this._other.Folder, "until");
            await File.WriteAllTextAsync(until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Echo), ServiceFolder.Filter("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            control.UnloadTimeout = TimeSpan.FromMilliseconds(300);
            this._folder!.Filters[0]!["HandlerClass"] = Lingering;
            this._folder.Filters[0]!["Until"] = until;
            this._folder.Filters[1]!["HandlerClass"] = Marking;
            this._folder.Filters[1]!["Fail"] = "no licence";
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();
            File.Delete(until);
            control.UnloadTimeout = TimeSpan.FromSeconds(10);

            Assert.Contains("still loaded", Assert.Single(refused.Lines, l => l.StartsWith(this._plugin.Assembly, StringComparison.Ordinal)));
            Assert.Equal(0, (await control.PauseAsync()).ExitCode); // so that the files can be deleted
        }

        [Fact]
        public async Task A_resume_whose_second_handler_cannot_be_created_disposes_the_first()
        {
            string first = Path.Combine(Path.GetTempPath(), "beryllium-mark-" + Guid.NewGuid().ToString("N"));
            (HandlerControl control, _) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Marking, ("Disposed", first)),
                ServiceFolder.Filter("groups", this._other.Assembly, Marking, ("Disposed", first)));
            _ = await control.PauseAsync();
            File.Delete(first);
            this._folder!.Filters[1]!["Fail"] = "no licence";
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, static l => l.Contains("groups", StringComparison.Ordinal) && l.Contains("no licence", StringComparison.Ordinal));
            Assert.True(File.Exists(first));
            File.Delete(first);
            this._plugin.Replace();
            this._other.Replace();
            _ = this._folder.Filters[1]!.AsObject().Remove("Fail");
            this._folder.Save();
            Assert.Equal(0, (await control.ResumeAsync()).ExitCode);
            _ = await control.PauseAsync(); // so that the last handlers write the file now, not after the test
            File.Delete(first);
        }

        [Theory]
        [InlineData("constructor", "did not finish")]
        [InlineData("dispose", "being disposed")]
        public async Task A_new_handler_that_hangs_does_not_block_the_commands(string where, string said)
        {
            string until = Path.Combine(this._other.Folder, "until");
            await File.WriteAllTextAsync(until, "", TestContext.Current.CancellationToken);
            (HandlerControl control, _) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Echo), ServiceFolder.Filter("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            control.CreateTimeout = control.DisposeTimeout = control.UnloadTimeout = TimeSpan.FromMilliseconds(500);
            JsonNode users = this._folder!.Filters[0]!, groups = this._folder.Filters[1]!;
            users["HandlerClass"] = Hanging;
            users["HangIn"] = where;
            users["Until"] = until;
            groups["HandlerClass"] = Marking;
            groups["Fail"] = "no licence"; // so that the first one is disposed again
            this._folder.Save();

            ControlResult refused;
            try
            {
                refused = await Task.Run(control.ResumeAsync).WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
            }
            finally
            {
                File.Delete(until);
            }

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
        public async Task Reordered_filters_keep_their_own_settings()
        {
            (HandlerControl control, List<IFilterHandler> handlers) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Echo),
                ServiceFolder.Filter("groups", this._other.Assembly, Marking, ("Disposed", Path.Combine(this._other.Folder, "groups"))));
            _ = await control.PauseAsync();
            JsonNode users = this._folder!.Filters[0]!;
            this._folder.Filters.RemoveAt(0);
            this._folder.Filters.Add(users);
            this._folder.Save();

            ControlResult result = await control.ResumeAsync();

            Assert.Equal(0, result.ExitCode);
            Assert.DoesNotContain(result.Lines, static l => l.Contains("restart", StringComparison.Ordinal));
            Assert.Equal([Echo, Marking], handlers.Select(static h => h.Name));
        }

        [Fact]
        public async Task A_filter_gone_from_the_settings_refuses_the_resume()
        {
            (HandlerControl control, _) = Start(
                ServiceFolder.Filter("users", this._plugin.Assembly, Echo), ServiceFolder.Filter("groups", this._other.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Filters.RemoveAt(1);
            this._folder.Save();

            ControlResult refused = await control.ResumeAsync();

            Assert.Equal(2, refused.ExitCode);
            Assert.Contains(refused.Lines, static l => l.Contains("\"groups\"", StringComparison.Ordinal) && l.Contains("restart", StringComparison.Ordinal));
        }

        [Fact]
        public async Task A_writer_password_added_since_the_start_does_not_count_for_IDirectoryReader()
        {
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Echo));
            _ = await control.PauseAsync();
            this._folder!.Filters[0]!["HandlerClass"] = Reading;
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
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Echo));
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
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Echo));

            Assert.Equal(2, (await control.ResumeAsync()).ExitCode);
        }

        [Fact]
        public async Task A_command_before_every_handler_exists_is_refused()
        {
            this._folder = new ServiceFolder(ServiceFolder.Filter("users", this._plugin.Assembly, Echo), ServiceFolder.Filter("groups", this._plugin.Assembly, Echo));
            this._host = this._folder.Build();
            HandlerControl control = this._host.Services.GetRequiredService<HandlerControl>();
            IFilterHandler first = control.Create(this._host.Services.GetRequiredService<BerylliumOptions>().Filters[0]);

            Assert.Equal(2, (await control.PauseAsync()).ExitCode);

            await HandleAsync(first); // not paused
        }

        [Fact]
        public async Task The_pause_shows_in_the_metrics()
        {
            (HandlerControl control, _) = Start(ServiceFolder.Filter("users", this._plugin.Assembly, Echo));
            using MetricCapture capture = new(this._host!.Services.GetRequiredService<BerylliumMetrics>());

            Assert.Equal(0, capture.Value("beryllium.handlers.paused"));
            _ = await control.PauseAsync();
            Assert.Equal(1, capture.Value("beryllium.handlers.paused"));
            _ = await control.ResumeAsync();
            Assert.Equal(0, capture.Value("beryllium.handlers.paused"));
        }
    }
}