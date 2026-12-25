using System.Threading.Channels;

using Beryllium.Commands;
using Beryllium.Diagnostics;
using Beryllium.Handlers;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests
{
    /// <summary>The whole path: the commands, the pipe, the monitor and handlers from files. Only eDirectory's stream is a stand-in.</summary>
    public sealed class PauseResumeTests
    {
        [Fact]
        public async Task Changes_made_while_the_handlers_are_replaced_are_delivered_after_the_resume()
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            using PluginCopy plugin = new();
            string notes = Path.Combine(plugin.Folder, "notes.txt");
            using ServiceFolder folder = new(ServiceFolder.Filter("users", plugin.Assembly, "Beryllium.Tests.Plugin.NotingHandler", ("Notes", notes), ("Tag", "old")));
            using IHost host = folder.Build();
            ChannelWriter<EdirEvent>? stream = null;
            int streams = 0;
            IServiceProvider services = host.Services;
            using EventMonitor monitor = new(services.GetRequiredService<BerylliumOptions>(), services.GetRequiredService<LdapConnectionFactory>(),
                services.GetRequiredService<IFilterHandlerFactory>(), services.GetRequiredService<ILogger<EventMonitor>>(), services.GetRequiredService<BerylliumMetrics>())
            {
                StartStream = (writer, _) =>
                {
                    stream = writer;
                    streams++;
                    return Task.FromResult<IAsyncDisposable>(new NoStream());
                },
            };
            ControlPipeServer pipe = services.GetServices<IHostedService>().OfType<ControlPipeServer>().Single();
            // Stopped on a failure too: it would otherwise be hidden by the folder that cannot be deleted.
            await using Running running = new(services.GetRequiredService<HandlerAssemblyLoader>(), pipe, monitor);
            await monitor.StartAsync(ct);
            await pipe.StartAsync(ct);
            await monitor.Ready.WaitAsync(TimeSpan.FromSeconds(10), ct);

            Create(stream!, "a");
            await TaskWait.UntilAsync(() => File.Exists(notes) && Pending(folder) == 0); // done: the file is not read while the handler writes it
            Assert.Equal((0, ""), await CommandAsync(ControlCommand.PauseName, folder));
            plugin.Replace();
            foreach (string cn in (string[])["b", "c", "d"])
            {
                Create(stream!, cn);
            }
            await TaskWait.UntilAsync(() => Pending(folder) == 3);
            Assert.Equal(3, Pending(folder));
            Assert.Equal(["old cn=a,ou=users,o=x"], Lines(notes));

            folder.Filters[0]!["Tag"] = "new";
            folder.Save();
            Assert.Equal((0, ""), await CommandAsync(ControlCommand.ResumeName, folder));
            await TaskWait.UntilAsync(() => Pending(folder) == 0);

            Assert.Equal(["old cn=a,ou=users,o=x", "new cn=b,ou=users,o=x", "new cn=c,ou=users,o=x", "new cn=d,ou=users,o=x"], Lines(notes));
            Assert.Equal(0, Pending(folder));
            Assert.Equal(1, streams);
        }

        private static void Create(ChannelWriter<EdirEvent> stream, string cn) =>
            Assert.True(stream.TryWrite(new EdirEvent((int)EdirEventType.CreateEntry, 1, EdirEventDataType.EntryEventData, Entry: $"cn={cn},ou=users,o=x")));

        private static string[] Lines(string file) => File.Exists(file) ? File.ReadAllLines(file) : [];

        private static int Pending(ServiceFolder folder) => SpoolStore.CountsOf(folder.PendingEvents)?.GetValueOrDefault("users").Pending ?? 0;

        /// <summary>Runs the command as a process of its own would, and returns its exit code and what it wrote as an error.</summary>
        private static Task<(int ExitCode, string Error)> CommandAsync(string name, ServiceFolder folder)
        {
            IConfiguration settings = new ConfigurationBuilder().AddJsonFile(folder.File("config/appsettings.json")).Build();
            return Task.Run(() =>
            {
                using StringWriter output = new(), error = new();
                return (ControlCommand.Run(name, [], output, error, settings), error.ToString());
            });
        }

        private sealed class Running(HandlerAssemblyLoader loader, params IHostedService[] services) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                foreach (IHostedService service in services)
                {
                    await service.StopAsync(CancellationToken.None);
                }
                _ = loader.Unload(); // so that the plugin's folder can be deleted
            }
        }

        private sealed class NoStream : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}