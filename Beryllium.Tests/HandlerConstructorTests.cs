using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;

using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beryllium.Tests
{
    /// <summary>How the service picks and calls a handler class's constructor, and what startup refuses.</summary>
    public sealed class HandlerConstructorTests
    {
        private readonly IConfiguration _settings;
        private readonly IConfigurationSection _section;

        public HandlerConstructorTests()
        {
            this._settings = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Beryllium:Drivers:0:Target"] = "x" }).Build();
            this._section = this._settings.GetSection("Beryllium:Drivers:0");
        }

        private static ServiceProvider Services()
        {
            ServiceCollection services = new();
            services.AddLogging();
            services.AddSingleton(TimeProvider.System);
            return services.BuildServiceProvider();
        }

        [Fact]
        public void A_handler_gets_its_filters_section_and_services()
        {
            using ServiceProvider services = Services();

            WithSection handler = Assert.IsType<WithSection>(HandlerConstructor.Create(typeof(WithSection), services, this._settings, this._section));

            Assert.Equal("x", handler.Section["Target"]);
        }

        [Fact]
        public void A_second_constructor_that_takes_the_section_does_not_break_the_one_the_service_can_call()
        {
            using ServiceProvider services = Services();

            TestConstructor handler = Assert.IsType<TestConstructor>(HandlerConstructor.Create(typeof(TestConstructor), services, this._settings, this._section));

            Assert.True(handler.Production);
        }

        [Fact]
        public void The_widest_constructor_the_service_can_call_is_used()
        {
            using ServiceProvider services = Services();

            TwoUsable handler = Assert.IsType<TwoUsable>(HandlerConstructor.Create(typeof(TwoUsable), services, this._settings, this._section));

            Assert.NotNull(handler.Time);
        }

        [Fact]
        public void A_constructor_the_service_cannot_call_is_refused_at_startup()
        {
            using ServiceProvider services = Services();

            string? problem = HandlerConstructor.Problem(typeof(NeedsUnknown), services.GetRequiredService<IServiceProviderIsService>());

            Assert.Contains("Beryllium.Tests.HandlerConstructorTests+Unknown", problem);
            Assert.Null(HandlerConstructor.Problem(typeof(TestConstructor), services.GetRequiredService<IServiceProviderIsService>()));
        }

        [Fact]
        public void The_validator_names_the_filter_whose_handler_cannot_be_constructed()
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Drivers = [new DriverOptions { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class }],
            };

            // EchoHandler takes ILogger<EchoHandler>, which this service provider lacks.
            using ServiceProvider bare = new ServiceCollection().BuildServiceProvider();
            string failure = Assert.Single(new SettingsValidator(null, bare.GetRequiredService<IServiceProviderIsService>()).Validate(null, options).Failures!);

            Assert.StartsWith("Beryllium:Drivers:0:HandlerClass (driver \"users\"): ", failure);
            Assert.Contains("ILogger", failure);
            using ServiceProvider services = Services();
            Assert.True(new SettingsValidator(null, services.GetRequiredService<IServiceProviderIsService>()).Validate(null, options).Succeeded);
        }

        [Fact]
        public void The_plugin_names_the_handler_in_the_log()
        {
            PluginFilterHandler handler = new(new DriverOptions { Name = "users", Filter = { BaseDn = "o=org" }, HandlerAssembly = TestPlugin.Assembly, HandlerClass = TestPlugin.Class },
                new WithSection(this._section), new BerylliumOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginFilterHandler>.Instance);

            Assert.Equal(typeof(WithSection).FullName, ((IFilterHandler)handler).Name);
            Assert.Equal(nameof(Other), ((IFilterHandler)new Other()).Name);
        }

        [Fact]
        public void Services_that_are_no_part_of_the_handler_contract_are_not_given()
        {
            ServiceCollection collection = new();
            collection.AddLogging();
            collection.AddOptions();
            collection.AddSingleton<Unknown>();
            using ServiceProvider services = collection.BuildServiceProvider(validateScopes: true);
            IServiceProviderIsService known = services.GetRequiredService<IServiceProviderIsService>();

            // IOptionsSnapshot is registered, but cannot be resolved outside a scope: it would fail only once the monitor starts.
            Assert.Contains("IOptionsSnapshot", HandlerConstructor.Problem(typeof(NeedsSnapshot), known));
            Assert.NotNull(HandlerConstructor.Problem(typeof(NeedsUnknown), known));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void A_constructor_whose_parameter_types_do_not_load_is_passed_over(bool hasAnother)
        {
            using ServiceProvider services = Services();
            Type type = HandlerWithMissingParameterType(hasAnother);

            string? problem = HandlerConstructor.Problem(type, services.GetRequiredService<IServiceProviderIsService>());

            if (hasAnother)
            {
                Assert.Null(problem);
            }
            else
            {
                Assert.Contains("a parameter's type does not load", problem);
                Assert.Contains("Beryllium.NotDeployed", problem);
            }
        }

        [Fact]
        public void A_constructor_with_an_attribute_that_does_not_load_can_be_used()
        {
            PersistedAssemblyBuilder missing = new(new AssemblyName("Beryllium.NotDeployed"), typeof(object).Assembly);
            TypeBuilder attribute = missing.DefineDynamicModule("m").DefineType("NoteAttribute", TypeAttributes.Public, typeof(Attribute));
            ConstructorBuilder note = attribute.DefineDefaultConstructor(MethodAttributes.Public);
            _ = attribute.CreateType();
            PersistedAssemblyBuilder assembly = new(new AssemblyName("Beryllium.Broken"), typeof(object).Assembly);
            TypeBuilder handler = assembly.DefineDynamicModule("m").DefineType("BrokenHandler", TypeAttributes.Public);
            ConstructorBuilder constructor = handler.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [typeof(IConfigurationSection)]);
            constructor.GetILGenerator().Emit(OpCodes.Ret);
            constructor.SetCustomAttribute(note, [1, 0, 0, 0]);
            _ = handler.CreateType();
            using ServiceProvider services = Services();

            Assert.Null(HandlerConstructor.Problem(Load(assembly), services.GetRequiredService<IServiceProviderIsService>()));
        }

        private static Type Load(PersistedAssemblyBuilder assembly)
        {
            using MemoryStream file = new();
            assembly.Save(file);
            file.Position = 0;
            return new AssemblyLoadContext("broken", isCollectible: true).LoadFromStream(file).GetType("BrokenHandler", throwOnError: true)!;
        }

        /// <summary>
        /// A class whose constructor takes a type from an assembly that is not there, next to one that takes the filter's
        /// section when <paramref name="hasAnother"/>.
        /// </summary>
        private static Type HandlerWithMissingParameterType(bool hasAnother)
        {
            PersistedAssemblyBuilder missing = new(new AssemblyName("Beryllium.NotDeployed"), typeof(object).Assembly);
            TypeBuilder fake = missing.DefineDynamicModule("m").DefineType("Fake", TypeAttributes.Public);
            _ = fake.CreateType();

            PersistedAssemblyBuilder assembly = new(new AssemblyName("Beryllium.Broken"), typeof(object).Assembly);
            TypeBuilder handler = assembly.DefineDynamicModule("m").DefineType("BrokenHandler", TypeAttributes.Public);
            Type[] parameters = hasAnother ? [fake, typeof(IConfigurationSection)] : [fake];
            foreach (Type parameter in parameters)
            {
                handler.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, [parameter]).GetILGenerator().Emit(OpCodes.Ret);
            }
            _ = handler.CreateType();
            return Load(assembly);
        }

        public sealed class NeedsSnapshot(Microsoft.Extensions.Options.IOptionsSnapshot<BerylliumOptions> options) : Handler
        {
            public object Options => options;
        }

        public sealed class Unknown
        {
        }

        public abstract class Handler : IDirectoryChangeHandler
        {
            public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) =>
                Task.FromResult<HandlerResponse?>(null);
        }

        public sealed class WithSection(IConfigurationSection section) : Handler
        {
            public IConfigurationSection Section => section;
        }

        public sealed class TestConstructor : Handler
        {
            public TestConstructor(ILogger<TestConstructor> logger) => this.Production = logger is not null;

            public TestConstructor(IConfigurationSection section, Unknown fake) => this.Production = section is null && fake is null;

            public bool Production { get; }
        }

        public sealed class TwoUsable : Handler
        {
            public TwoUsable(ILogger<TwoUsable> logger) => this.Logger = logger;

            public TwoUsable(ILogger<TwoUsable> logger, TimeProvider time)
            {
                this.Logger = logger;
                this.Time = time;
            }

            public ILogger Logger { get; }

            public TimeProvider? Time { get; }
        }

        public sealed class NeedsUnknown(Unknown unknown) : Handler
        {
            public Unknown Unknown => unknown;
        }

        private sealed class Other : IFilterHandler
        {
            public Task HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}