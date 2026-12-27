using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography.X509Certificates;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Options;
using Beryllium.Tests.Doubles;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests
{
    /// <summary>
    /// Handler assemblies can be unloaded, so that their files can be replaced. Whatever touches the loaded types is in
    /// methods that are not inlined: a local left in the test itself would keep the assembly loaded.
    /// </summary>
    public sealed class HandlerUnloadTests : IAsyncDisposable
    {
        private readonly PluginCopy _plugin = new();
        private readonly HandlerAssemblyLoader _loader = new();
        private readonly ServiceProvider _services;

        public HandlerUnloadTests()
        {
            ServiceCollection services = new();
            _ = services.AddLogging();
            _ = services.AddSingleton(new BerylliumOptions());
            this._services = services.BuildServiceProvider();
        }

        public async ValueTask DisposeAsync()
        {
            await this._services.DisposeAsync();
            await UnloadingAssembly.WaitAsync(this._loader.Unload(), TimeSpan.FromSeconds(5));
            this._plugin.Dispose();
        }

        private FilterHandlerFactory Factory(params IEnumerable<KeyValuePair<string, string?>> settings) =>
            new(this._services, this._loader, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

        private FilterOptions Filter(string? handlerClass = null) => new() { Name = "users", BaseDn = "o=x", HandlerAssembly = this._plugin.Assembly, HandlerClass = handlerClass ?? TestPlugin.Class };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void CreateAndCall(string? handlerClass = null)
        {
            IFilterHandler handler = Factory().Create(Filter(handlerClass));
            handler.HandleAsync(new DirectoryChangeEvent("users", DirectoryChangeType.Add, "cn=a,o=x", null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() },
                CancellationToken.None).GetAwaiter().GetResult();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private (int Type, int Assembly) Identity()
        {
            Type type = this._loader.Resolve(this._plugin.Assembly, TestPlugin.Class);
            return (RuntimeHelpers.GetHashCode(type), RuntimeHelpers.GetHashCode(type.Assembly));
        }

        [Fact]
        public async Task An_unloaded_handler_that_logged_and_was_called_leaves_its_file_replaceable()
        {
            CreateAndCall();
            _ = Assert.ThrowsAny<UnauthorizedAccessException>(this._plugin.Replace); // loaded: the file is locked

            UnloadingAssembly unloading = Assert.Single(this._loader.Unload());
            await UnloadingAssembly.WaitAsync([unloading], TimeSpan.FromSeconds(5));

            Assert.False(unloading.IsLoaded);
            Assert.Equal(this._plugin.Assembly, unloading.Path);
            this._plugin.Replace();
        }

        [Fact]
        public async Task A_handler_that_leaves_nothing_behind_is_seen_as_unloaded_at_the_first_look()
        {
            CreateAndCall();

            IReadOnlyList<UnloadingAssembly> unloading = this._loader.Unload();
            await UnloadingAssembly.WaitAsync(unloading, TimeSpan.Zero);

            Assert.False(Assert.Single(unloading).IsLoaded);
        }

        [Fact]
        public async Task A_handler_that_wrote_its_own_class_as_JSON_unloads()
        {
            CreateAndCall("Beryllium.Tests.Plugin.JsonHandler");

            UnloadingAssembly unloading = Assert.Single(this._loader.Unload());
            await UnloadingAssembly.WaitAsync([unloading], TimeSpan.FromSeconds(5));

            Assert.False(unloading.IsLoaded);
            this._plugin.Replace();
        }

        /// <summary>Calls the plugin itself, for what it returns: types of Beryllium.API, which is the service's.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private HandlerResponse? ResponseOf(string handlerClass, params IEnumerable<KeyValuePair<string, string?>> settings)
        {
            PluginFilterHandler handler = Assert.IsType<PluginFilterHandler>(Factory(settings).Create(Filter(handlerClass)));
            HandlerResponse? response = handler.Handler.HandleAsync(new DirectoryChangeEvent("users", DirectoryChangeType.Add, "cn=a,o=x", null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() },
                CancellationToken.None).GetAwaiter().GetResult();
            handler.DisposeAsync().AsTask().GetAwaiter().GetResult();
            return response;
        }

        [Fact]
        public async Task A_handler_derived_from_NullDriverBase_writes_back_and_unloads()
        {
            HandlerResponse? response = ResponseOf("Beryllium.Tests.Plugin.BaseHandler");
            Assert.Equal("cn=a,o=x", Assert.IsType<ModifyEntry>(Assert.Single(response!.Records)).Dn);

            UnloadingAssembly unloading = Assert.Single(this._loader.Unload());
            await UnloadingAssembly.WaitAsync([unloading], TimeSpan.FromSeconds(5));

            Assert.False(unloading.IsLoaded);
            this._plugin.Replace();
            GC.KeepAlive(response);
        }

        /// <summary>With a certificate, the handler's assembly also has the method .NET calls to check it.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task A_handler_that_called_a_web_service_with_its_own_classes_unloads(bool https)
        {
            using X509Certificate2? certificate = https ? TestCertificates.CreateForTls("127.0.0.1") : null;
            using OneAnswerWebServer server = new("""{"id":"42"}""", certificate: certificate);
            HandlerResponse? response = ResponseOf("Beryllium.Tests.Plugin.RestHandler",
                [new("Beryllium:Filters:0:Name", "users"), new("Beryllium:Filters:0:Rest:Target", server.Address), new("Beryllium:Filters:0:Rest:TrustedCertificateThumbprint", certificate?.Thumbprint)]);
            Assert.Equal("employeeNumber", Assert.Single(Assert.IsType<ModifyEntry>(Assert.Single(response!.Records)).Modifications).Attribute);

            UnloadingAssembly unloading = Assert.Single(this._loader.Unload());
            await UnloadingAssembly.WaitAsync([unloading], TimeSpan.FromSeconds(5));

            Assert.False(unloading.IsLoaded);
            this._plugin.Replace();
        }

        /// <summary>Copies the files that are not there yet as they are now, while no other run of the tests does so.</summary>
        private static void CopyOnce(IEnumerable<string> files, string folder)
        {
            using Mutex oneRun = new(false, "Beryllium.Tests.mixed-plugin");
            bool acquired;
            try
            {
                acquired = oneRun.WaitOne(TimeSpan.FromSeconds(30));
            }
            catch (AbandonedMutexException)
            {
                acquired = true; // a run that was killed left it; what it did not finish copying has another time
            }
            Assert.True(acquired, "Another run of the tests holds the mixed-plugin folder.");
            try
            {
                _ = Directory.CreateDirectory(folder);
                foreach (string file in files)
                {
                    string copy = Path.Combine(folder, Path.GetFileName(file));
                    if (File.GetLastWriteTimeUtc(copy) != File.GetLastWriteTimeUtc(file)) // a copy keeps the time
                    {
                        File.Copy(file, copy, overwrite: true);
                    }
                }
            }
            finally
            {
                oneRun.ReleaseMutex();
            }
        }

        [Fact]
        public async Task A_handler_with_a_mixed_library_loads_it_and_is_reported_as_never_unloading()
        {
            // A C++/CLI assembly every Windows has; .NET refuses it in a context that can be unloaded.
            string mixed = Environment.ExpandEnvironmentVariables(@"%windir%\Microsoft.NET\Framework64\v4.0.30319\System.Data.dll");
            Assert.SkipUnless(File.Exists(mixed), "The .NET Framework is not installed.");
            // Always the same folder: its files stay locked until the test process ends, so a new one each time would be left behind.
            string folder = Path.Combine(AppContext.BaseDirectory, "mixed-plugin");
            CopyOnce([.. Directory.GetFiles(TestPlugin.Folder), mixed], folder);
            string assembly = Path.Combine(folder, Path.GetFileName(TestPlugin.Assembly));

            Type type = this._loader.Resolve(assembly, TestPlugin.Class);
            Assert.NotNull(AssemblyLoadContext.GetLoadContext(type.Assembly)!.LoadFromAssemblyPath(Path.Combine(folder, "System.Data.dll")));

            UnloadingAssembly unloading = Assert.Single(this._loader.Unload());
            await UnloadingAssembly.WaitAsync([unloading], TimeSpan.FromMinutes(5)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // not waited for
            Assert.True(unloading.IsLoaded);
            Assert.Equal("System.Data.dll", unloading.MixedLibrary);
            Assert.Same(type, this._loader.Resolve(assembly, TestPlugin.Class)); // not a second copy at every pause
        }

        [Fact]
        public void After_an_unload_the_same_path_is_loaded_anew()
        {
            (int Type, int Assembly) before = Identity();
            Assert.Equal(before, Identity());

            _ = this._loader.Unload();

            Assert.NotEqual(before, Identity());
            Assert.Single(this._loader.Unload()); // the first one is forgotten
        }

        [Fact]
        public async Task An_assembly_still_referenced_is_reported_as_loaded()
        {
            IFilterHandler handler = Factory().Create(Filter());

            IReadOnlyList<UnloadingAssembly> unloading = this._loader.Unload();
            await UnloadingAssembly.WaitAsync(unloading, TimeSpan.FromMilliseconds(200));

            Assert.True(Assert.Single(unloading).IsLoaded);
            GC.KeepAlive(handler);
        }

        [Fact]
        public async Task A_file_that_did_not_load_is_not_kept_locked()
        {
            await File.WriteAllTextAsync(this._plugin.Assembly, "not an assembly", TestContext.Current.CancellationToken);
            Assert.NotNull(this._loader.Problem(this._plugin.Assembly, TestPlugin.Class));

            IReadOnlyList<UnloadingAssembly> unloading = this._loader.Unload();
            await UnloadingAssembly.WaitAsync(unloading, TimeSpan.FromSeconds(5));

            this._plugin.Replace();
            Assert.Null(this._loader.Problem(this._plugin.Assembly, TestPlugin.Class)); // read again, not remembered as broken
        }

        [Fact]
        public void A_handlers_logger_has_the_class_as_its_category()
        {
            CategoryLog log = new();
            using ServiceProvider services = new ServiceCollection().AddLogging(b => b.AddProvider(log)).BuildServiceProvider();

            _ = HandlerConstructor.Create(typeof(HandlerConstructorTests.TwoUsable), services, new ConfigurationBuilder().Build(), new ConfigurationBuilder().Build().GetSection("x"));

            Assert.Contains("Beryllium.Tests.HandlerConstructorTests.TwoUsable", log.Categories);
        }

        [Fact]
        public void The_settings_a_handler_gets_are_the_ones_given()
        {
            IConfiguration given = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Filters:0:Name"] = "groups",
                ["Beryllium:Filters:0:Reply"] = "wrong",
                ["Beryllium:Filters:1:Name"] = "users",
                ["Beryllium:Filters:1:Reply"] = "right",
            }).Build();
            FilterOptions filter = new() { Name = "users", BaseDn = "o=x", HandlerAssembly = typeof(TakesSettings).Assembly.Location, HandlerClass = typeof(TakesSettings).FullName };
            using ServiceProvider services = new ServiceCollection().AddLogging().AddSingleton(new BerylliumOptions())
                .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build()).BuildServiceProvider();

            PluginFilterHandler handler = Assert.IsType<PluginFilterHandler>(new FilterHandlerFactory(services, this._loader, services.GetRequiredService<IConfiguration>()).Create(filter, given));

            // The class is this one, loaded a second time in its own context, so its properties are read by name.
            Assert.Same(given, handler.Handler.GetType().GetProperty(nameof(TakesSettings.All))!.GetValue(handler.Handler));
            Assert.Equal("right", ((IConfigurationSection)handler.Handler.GetType().GetProperty(nameof(TakesSettings.Own))!.GetValue(handler.Handler)!)["Reply"]);
        }

        public sealed class TakesSettings(IConfiguration all, IConfigurationSection own) : IDirectoryChangeHandler
        {
            public IConfiguration All => all;

            public IConfigurationSection Own => own;

            public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.FromResult<HandlerResponse?>(null);
        }
    }
}