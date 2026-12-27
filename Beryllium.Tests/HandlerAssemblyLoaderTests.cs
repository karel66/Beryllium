using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    public sealed class HandlerAssemblyLoaderTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "beryllium-handlers-" + Guid.NewGuid().ToString("N"));
        private readonly HandlerAssemblyLoader _loader = new();
        private readonly List<HandlerLoadContext> _contexts = [];

        public HandlerAssemblyLoaderTests() => Directory.CreateDirectory(this._folder);

        public void Dispose()
        {
            this._contexts.ForEach(static c => c.Unload());
            _ = this._loader.Unload();
            PluginCopy.Delete(this._folder);
        }

        /// <summary>A load context that is unloaded after the test, so that its files can be deleted.</summary>
        private HandlerLoadContext Context(string path)
        {
            HandlerLoadContext context = HandlerLoadContext.For(path);
            this._contexts.Add(context);
            return context;
        }

        [Fact]
        public void The_handler_class_of_the_assembly_is_found_with_the_services_contract()
        {
            Type type = this._loader.Resolve(TestPlugin.Assembly, TestPlugin.Class);

            Assert.Equal(TestPlugin.Class, type.FullName);
            // The plugin folder has its own Beryllium.API.dll, but the service's is used, so the class is a handler here.
            Assert.True(typeof(IDirectoryChangeHandler).IsAssignableFrom(type));
            Assert.Same(typeof(IDirectoryChangeHandler).Assembly, type.GetInterfaces().Single(static i => i.Name == nameof(IDirectoryChangeHandler)).Assembly);
            Assert.Null(this._loader.Problem(TestPlugin.Assembly, TestPlugin.Class));
        }

        [Fact]
        public void An_assembly_is_loaded_once_for_every_driver_naming_it()
        {
            string sameFile = Path.Combine(TestPlugin.Folder.ToUpperInvariant(), "..", Path.GetFileName(TestPlugin.Folder), "Beryllium.Tests.Plugin.dll");

            Assert.Same(this._loader.Resolve(TestPlugin.Assembly, TestPlugin.Class), this._loader.Resolve($" {sameFile} ", $" {TestPlugin.Class} "));
        }

        [Fact]
        public void Each_driver_gets_the_class_it_names_from_an_assembly_with_several()
        {
            Type first = this._loader.Resolve(typeof(First).Assembly.Location, typeof(First).FullName);
            Type second = this._loader.Resolve(typeof(Second).Assembly.Location, typeof(Second).FullName);

            Assert.Equal(typeof(First).FullName, first.FullName);
            Assert.Equal(typeof(Second).FullName, second.FullName);
            Assert.Same(first.Assembly, second.Assembly);
        }

        [Fact]
        public void Environment_variables_in_the_path_are_expanded()
        {
            string variable = "BERYLLIUM_TEST_" + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable(variable, TestPlugin.Folder);
            try
            {
                Assert.Null(this._loader.Problem($@"%{variable}%\Beryllium.Tests.Plugin.dll", TestPlugin.Class));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, null);
            }
        }

        [Fact]
        public void A_library_the_handler_brings_is_its_own_even_when_the_service_has_it_too()
        {
            HandlerLoadContext context = this.Context(this.Bring("Novell.Directory.Ldap.NETStandard"));

            Assembly loaded = context.LoadFromAssemblyName(new AssemblyName("Novell.Directory.Ldap.NETStandard"));

            Assert.Same(context, AssemblyLoadContext.GetLoadContext(loaded));
            Assert.NotSame(typeof(LdapConnection).Assembly, loaded);
        }

        /// <summary>
        /// The framework's own libraries know only the service's copy of System.Text.Json, so a handler that brings one must not hand them its types.
        /// </summary>
        [Fact]
        public async Task A_handler_with_its_own_JSON_library_can_call_a_web_service()
        {
            using OneAnswerWebServer server = new("""{"id":"42"}""");
            Type type = this._loader.Resolve(this.Bring("System.Text.Json", "Beryllium.Drivers"), "Beryllium.Tests.Plugin.RestHandler");
            IConfiguration settings = new ConfigurationBuilder().AddInMemoryCollection([new("Filter:Rest:Target", server.Address)]).Build();
            IDirectoryChangeHandler handler = (IDirectoryChangeHandler)Activator.CreateInstance(type, settings.GetSection("Filter"))!;
            await using IAsyncDisposable disposing = (IAsyncDisposable)handler;

            HandlerResponse? response = await handler.HandleAsync(
                new DirectoryChangeEvent("users", DirectoryChangeType.Add, "cn=a,o=x", null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() },
                TestContext.Current.CancellationToken);

            Assert.Equal("employeeNumber", Assert.Single(Assert.IsType<ModifyEntry>(Assert.Single(response!.Records)).Modifications).Attribute);
            Assert.Contains(AssemblyLoadContext.GetLoadContext(type.Assembly)!.Assemblies, static a => a.GetName().Name == "System.Text.Json");
        }

        [Fact]
        public void A_shared_library_is_the_services_even_when_the_handler_brings_its_own()
        {
            HandlerLoadContext context = this.Context(this.Bring("Microsoft.Extensions.Logging.Abstractions", "Beryllium.API"));

            Assert.Same(typeof(ILogger).Assembly, context.LoadFromAssemblyName(new AssemblyName("Microsoft.Extensions.Logging.Abstractions")));
            Assert.Same(typeof(IDirectoryChangeHandler).Assembly, context.LoadFromAssemblyName(new AssemblyName("Beryllium.API")));
        }

        [Theory]
        [InlineData("Microsoft.Extensions.Logging.Abstractions")]
        [InlineData("Beryllium.API")]
        public void A_handler_built_against_a_newer_shared_library_is_refused_rather_than_given_its_own_copy(string library)
        {
            HandlerLoadContext context = this.Context(this.Bring(library));

            FileLoadException ex = Assert.Throws<FileLoadException>(() => context.LoadFromAssemblyName(new AssemblyName($"{library}, Version=99.0.0.0")));

            Assert.Contains("99.0.0.0", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(context.Assemblies, a => a.GetName().Name == library);
        }

        [Fact]
        public void A_Microsoft_Extensions_library_the_service_lacks_is_the_handlers_own()
        {
            const string Library = "Microsoft.Extensions.HandlerOnly";
            string plugin = this.Bring();
            PersistedAssemblyBuilder library = new(new AssemblyName(Library), typeof(object).Assembly);
            _ = library.DefineDynamicModule("m").DefineType("Something", TypeAttributes.Public).CreateType();
            library.Save(Path.Combine(this._folder, Library + ".dll"));
            HandlerLoadContext context = this.Context(plugin);

            Assembly loaded = context.LoadFromAssemblyName(new AssemblyName(Library));

            Assert.Same(context, AssemblyLoadContext.GetLoadContext(loaded));
        }

        /// <summary>
        /// A handler folder without a .deps.json (so the folder is its dependencies) holding the test plugin and copies of
        /// <paramref name="libraries"/> the service has, from its folder or the .NET framework's; the path of the plugin.
        /// </summary>
        private string Bring(params string[] libraries)
        {
            string plugin = Path.Combine(this._folder, "Beryllium.Tests.Plugin.dll");
            File.Copy(TestPlugin.Assembly, plugin);
            foreach (string library in libraries)
            {
                File.Copy(Assembly.Load(library).Location, Path.Combine(this._folder, library + ".dll"));
            }
            return plugin;
        }

        [Theory]
        [InlineData(null)]
        [InlineData("Acme.Handlers")] // a name
        [InlineData("Acme.Handlers.dll")]
        [InlineData("Beryllium.dll")] // there, seen from the service's folder
        [InlineData(@"\Handlers\Acme.Handlers.dll")] // no drive
        [InlineData("C:Acme.Handlers.dll")]
        [InlineData(@"%BERYLLIUM_NOT_SET%\Acme.Handlers.dll")]
        public void An_assembly_without_its_full_path_is_refused(string? assembly)
        {
            (string setting, string text) = Problem(assembly, TestPlugin.Class);

            Assert.Equal("HandlerAssembly", setting);
            Assert.StartsWith($"\"{assembly}\" is not a full path", text);
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => this._loader.Resolve(assembly, TestPlugin.Class));
            Assert.Equal($"HandlerAssembly: {text}", ex.Message);
        }

        [Fact]
        public void An_assembly_that_is_not_there_is_refused()
        {
            string missing = Path.Combine(this._folder, "Missing.dll");

            Assert.Equal(("HandlerAssembly", $"there is no file {missing}."), Problem(missing, TestPlugin.Class));
            Assert.Equal(("HandlerAssembly", $"there is no file {this._folder}."), Problem(this._folder, TestPlugin.Class));
        }

        [Theory]
        [InlineData("")]
        [InlineData("EchoHandler")] // no namespace
        [InlineData("beryllium.tests.plugin.echohandler")]
        [InlineData("Beryllium.Tests.Plugin.EchoHandler, Beryllium.Tests.Plugin")]
        public void A_class_the_assembly_does_not_have_is_refused(string handlerClass)
        {
            (string setting, string text) = Problem(TestPlugin.Assembly, handlerClass);

            Assert.Equal("HandlerClass", setting);
            Assert.StartsWith($"{TestPlugin.Assembly} has no class \"{handlerClass}\"", text);
        }

        [Theory]
        [InlineData(typeof(NotAHandler))]
        [InlineData(typeof(AbstractHandler))]
        [InlineData(typeof(InternalHandler))]
        [InlineData(typeof(GenericHandler<>))]
        public void A_class_that_cannot_be_a_handler_is_refused(Type type)
        {
            (string setting, string text) = Problem(type.Assembly.Location, type.FullName);

            Assert.Equal("HandlerClass", setting);
            Assert.EndsWith("is not a public, non-abstract class implementing Beryllium.API.IDirectoryChangeHandler.", text);
        }

        [Fact]
        public void A_class_whose_base_class_is_not_deployed_is_a_problem_not_a_crash()
        {
            PersistedAssemblyBuilder missing = new(new AssemblyName("Beryllium.NotDeployed"), typeof(object).Assembly);
            Type notDeployed = missing.DefineDynamicModule("m").DefineType("Base", TypeAttributes.Public).CreateType();
            PersistedAssemblyBuilder assembly = new(new AssemblyName("Beryllium.Broken"), typeof(object).Assembly);
            _ = assembly.DefineDynamicModule("m").DefineType("Broken", TypeAttributes.Public, notDeployed).CreateType();
            string path = Path.Combine(this._folder, "Beryllium.Broken.dll");
            assembly.Save(path);

            (string setting, string text) = Problem(path, "Broken");

            Assert.Equal("HandlerClass", setting);
            Assert.StartsWith($"Broken in {path} does not load: ", text);
            Assert.Contains("Beryllium.NotDeployed", text);
        }

        [Fact]
        public void A_file_that_is_not_an_assembly_is_refused()
        {
            string path = Path.Combine(this._folder, "Broken.dll");
            File.WriteAllText(path, "not a dll");

            (string setting, string text) = Problem(path, TestPlugin.Class);

            Assert.Equal("HandlerAssembly", setting);
            Assert.StartsWith($"{path} does not load: ", text);
        }

        [Fact]
        public void An_assembly_with_a_broken_deps_json_is_a_problem_not_a_crash()
        {
            string path = this.Bring();
            File.WriteAllText(Path.ChangeExtension(path, ".deps.json"), "{ \"runtimeTarget\": ");

            (string setting, string text) = Problem(path, TestPlugin.Class);

            Assert.Equal("HandlerAssembly", setting);
            Assert.StartsWith($"{path} does not load: ", text);
        }

        [Fact]
        public void A_path_longer_than_Windows_takes_is_a_problem_not_a_crash()
        {
            (string setting, string text) = Problem($@"C:\{new string('a', 40_000)}.dll", TestPlugin.Class);

            Assert.Equal("HandlerAssembly", setting);
            Assert.StartsWith("it is not a path that can be used: ", text);
        }

        [Fact]
        public void An_assembly_that_cannot_be_read_is_a_problem_not_a_crash()
        {
            string path = Path.Combine(this._folder, "Locked.dll");
            File.Copy(TestPlugin.Assembly, path);
            using FileStream locked = new(path, FileMode.Open, FileAccess.Read, FileShare.None);

            Assert.StartsWith($"{path} does not load: ", Problem(path, TestPlugin.Class).Text);
        }

        private (string Setting, string Text) Problem(string? assembly, string? handlerClass)
        {
            (string Setting, string Text)? problem = this._loader.Problem(assembly, handlerClass);
            Assert.NotNull(problem);
            return problem.Value;
        }

        [Fact]
        public void The_validator_names_the_driver_and_the_setting_to_correct()
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Drivers =
                [
                    new DriverOptions { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class },
                    new DriverOptions { Name = "groups", Filter = { BaseDn = "o=org" }, HandlerAssembly = "Acme.Handlers", HandlerClass = TestPlugin.Class },
                    new DriverOptions { Name = "roles", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = "Acme.Roles" },
                    new DriverOptions { Name = "none", Filter = { BaseDn = "o=org" }, HandlerClass = " " },
                    new DriverOptions { Name = "both", Filter = { BaseDn = "o=org" }, HandlerAssembly = "Acme.Handlers" },
                    new DriverOptions { Name = "classless", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly },
                ],
            };

            Assert.Collection(new SettingsValidator().Validate(null, options).Failures!,
                static p => Assert.StartsWith("Beryllium:Drivers:1:HandlerAssembly (driver \"groups\"): \"Acme.Handlers\" is not a full path", p),
                static p => Assert.StartsWith("Beryllium:Drivers:2:HandlerClass (driver \"roles\"): ", p),
                static p => Assert.StartsWith("Beryllium:Drivers:3:HandlerAssembly (driver \"none\"): it is required", p),
                static p => Assert.StartsWith("Beryllium:Drivers:3:HandlerClass (driver \"none\"): it is required", p),
                static p => Assert.StartsWith("Beryllium:Drivers:4:HandlerClass (driver \"both\"): it is required", p),
                static p => Assert.StartsWith("Beryllium:Drivers:4:HandlerAssembly (driver \"both\"): \"Acme.Handlers\" is not a full path", p),
                static p => Assert.StartsWith("Beryllium:Drivers:5:HandlerClass (driver \"classless\"): it is required", p));
        }

        [Fact]
        public void A_retry_delay_out_of_range_is_refused()
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Handlers = { MaxRetryDelaySeconds = 0 },
                Drivers = [new DriverOptions { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class }],
            };

            Assert.Equal("Beryllium:Handlers: MaxRetryDelaySeconds 0 is not between 1 and 86400.",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        public class NotAHandler;

        public abstract class AbstractHandler : IDirectoryChangeHandler
        {
            public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) =>
                Task.FromResult<HandlerResponse?>(null);
        }

        public sealed class First : AbstractHandler;

        public sealed class Second : AbstractHandler;

        internal sealed class InternalHandler : AbstractHandler;

        public sealed class GenericHandler<T> : AbstractHandler;
    }
}