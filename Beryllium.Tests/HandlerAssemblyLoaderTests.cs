using System.Reflection;
using System.Runtime.Loader;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.Logging;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class HandlerAssemblyLoaderTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "beryllium-handlers-" + Guid.NewGuid().ToString("N"));

        public HandlerAssemblyLoaderTests() => Directory.CreateDirectory(this._folder);

        public void Dispose()
        {
            try
            {
                Directory.Delete(this._folder, recursive: true);
            }
            catch (UnauthorizedAccessException)
            {
                // A loaded assembly stays locked until the process ends.
            }
        }

        [Fact]
        public void The_handler_class_of_the_assembly_is_found_with_the_services_contract()
        {
            HandlerAssemblyLoader loader = new();

            Type type = loader.Resolve("Handlers", TestPlugin.Name);

            Assert.Equal("Beryllium.Tests.Plugin.EchoHandler", type.FullName);
            // The plugin folder has its own Beryllium.API.dll, but the service's is used, so the class is a handler here.
            Assert.True(typeof(IDirectoryChangeHandler).IsAssignableFrom(type));
            Assert.Same(typeof(IDirectoryChangeHandler).Assembly, type.GetInterfaces().Single(static i => i.Name == nameof(IDirectoryChangeHandler)).Assembly);
            Assert.Null(loader.Problem("Handlers", TestPlugin.Name));
        }

        [Fact]
        public void An_assembly_is_loaded_once_for_every_filter_naming_it()
        {
            HandlerAssemblyLoader loader = new();

            Assert.Same(loader.Resolve("Handlers", TestPlugin.Name), loader.Resolve("Handlers", " " + TestPlugin.Name + " "));
        }

        [Fact]
        public void A_rooted_handlers_path_and_a_flat_assembly_file_are_found()
        {
            string source = Path.Combine(AppContext.BaseDirectory, "Handlers", TestPlugin.Name);
            foreach (string file in Directory.GetFiles(source))
            {
                File.Copy(file, Path.Combine(this._folder, Path.GetFileName(file)));
            }

            Assert.Equal("Beryllium.Tests.Plugin.EchoHandler", new HandlerAssemblyLoader().Resolve(this._folder, TestPlugin.Name).FullName);
        }

        [Fact]
        public void A_library_the_handler_brings_is_its_own_even_when_the_service_has_it_too()
        {
            HandlerLoadContext context = new(this.Bring("Novell.Directory.Ldap.NETStandard"));

            Assembly loaded = context.LoadFromAssemblyName(new AssemblyName("Novell.Directory.Ldap.NETStandard"));

            Assert.Same(context, AssemblyLoadContext.GetLoadContext(loaded));
            Assert.NotSame(typeof(LdapConnection).Assembly, loaded);
        }

        [Fact]
        public void A_shared_library_is_the_services_even_when_the_handler_brings_its_own()
        {
            HandlerLoadContext context = new(this.Bring("Microsoft.Extensions.Logging.Abstractions", "Beryllium.API"));

            Assert.Same(typeof(ILogger).Assembly, context.LoadFromAssemblyName(new AssemblyName("Microsoft.Extensions.Logging.Abstractions")));
            Assert.Same(typeof(IDirectoryChangeHandler).Assembly, context.LoadFromAssemblyName(new AssemblyName("Beryllium.API")));
        }

        [Theory]
        [InlineData("Microsoft.Extensions.Logging.Abstractions")]
        [InlineData("Beryllium.API")]
        public void A_handler_built_against_a_newer_shared_library_is_refused_rather_than_given_its_own_copy(string library)
        {
            HandlerLoadContext context = new(this.Bring(library));

            FileLoadException ex = Assert.Throws<FileLoadException>(() => context.LoadFromAssemblyName(new AssemblyName($"{library}, Version=99.0.0.0")));

            Assert.Contains("99.0.0.0", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(context.Assemblies, a => a.GetName().Name == library);
        }

        /// <summary>
        /// A handler folder without a .deps.json (so the folder is its dependencies) holding the test plugin and copies of
        /// <paramref name="libraries"/> from the service's folder; the path of the plugin.
        /// </summary>
        private string Bring(params string[] libraries)
        {
            string plugin = Path.Combine(this._folder, TestPlugin.Name + ".dll");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Handlers", TestPlugin.Name, TestPlugin.Name + ".dll"), plugin);
            foreach (string library in libraries)
            {
                File.Copy(Path.Combine(AppContext.BaseDirectory, library + ".dll"), Path.Combine(this._folder, library + ".dll"));
            }
            return plugin;
        }

        [Theory]
        [InlineData(null, "no Assembly is set")]
        [InlineData(" ", "no Assembly is set")]
        [InlineData("Acme.Handlers.dll", "ends with .dll")]
        [InlineData(@"..\Acme.Handlers", "is not an assembly name")]
        [InlineData("C:Acme", "is not an assembly name")]
        [InlineData("Acme.Missing", "Acme.Missing.dll")]
        public void A_missing_or_misnamed_assembly_is_refused(string? assembly, string problem)
        {
            Assert.Contains(problem, new HandlerAssemblyLoader().Problem(this._folder, assembly));
            Assert.Throws<InvalidOperationException>(() => new HandlerAssemblyLoader().Resolve(this._folder, assembly));
        }

        [Fact]
        public void An_assembly_without_a_handler_class_is_refused()
        {
            Directory.CreateDirectory(Path.Combine(this._folder, "Empty"));
            File.Copy(typeof(IDirectoryChangeHandler).Assembly.Location, Path.Combine(this._folder, "Empty", "Empty.dll"));

            Assert.Contains("has no public class implementing Beryllium.API.IDirectoryChangeHandler",
                new HandlerAssemblyLoader().Problem(this._folder, "Empty"));
        }

        [Fact]
        public void A_file_that_is_not_an_assembly_is_refused()
        {
            File.WriteAllText(Path.Combine(this._folder, "Broken.dll"), "not a dll");

            Assert.Contains("does not load", new HandlerAssemblyLoader().Problem(this._folder, "Broken"));
        }

        [Fact]
        public void An_assembly_that_cannot_be_read_is_a_problem_not_a_crash()
        {
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Handlers", TestPlugin.Name, TestPlugin.Name + ".dll"),
                Path.Combine(this._folder, "Locked.dll"));
            using FileStream locked = new(Path.Combine(this._folder, "Locked.dll"), FileMode.Open, FileAccess.Read, FileShare.None);

            Assert.Contains("does not load", new HandlerAssemblyLoader().Problem(this._folder, "Locked"));
        }

        [Fact]
        public void The_services_loader_resolves_the_handlers_folder_against_the_given_base_folder()
        {
            Microsoft.Extensions.DependencyInjection.ServiceCollection services = new();
            Microsoft.Extensions.Configuration.IConfiguration configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
            new Startup(configuration, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), this._folder).ConfigureBeryllium(services);
            using Microsoft.Extensions.DependencyInjection.ServiceProvider provider =
                Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);

            HandlerAssemblyLoader loader = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
                .GetRequiredService<HandlerAssemblyLoader>(provider);

            Assert.Equal(Path.Combine(this._folder, "Handlers"), loader.Directory("Handlers"));
        }

        [Fact]
        public void The_validator_names_the_filters_assembly_setting()
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Filters =
                [
                    new MonitoredSearch { Name = "users", BaseDn = "o=org", Assembly = TestPlugin.Name },
                    new MonitoredSearch { Name = "groups", BaseDn = "o=org", Assembly = "Acme.Missing" },
                ],
            };

            string failure = Assert.Single(new SettingsValidator().Validate(null, options).Failures!);

            Assert.StartsWith("Beryllium:Filters:1:Assembly (filter \"groups\"): neither ", failure);
        }

        [Theory]
        [InlineData("", 300, "Path is empty")]
        [InlineData("Handlers", 0, "MaxRetryDelaySeconds 0 is not between 1 and 86400.")]
        public void Bad_handler_settings_are_refused(string path, int maxRetryDelaySeconds, string problem)
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Handlers = { Path = path, MaxRetryDelaySeconds = maxRetryDelaySeconds },
                Filters = [new MonitoredSearch { Name = "users", BaseDn = "o=org", Assembly = TestPlugin.Name }],
            };

            Assert.Contains(problem, Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }
    }
}