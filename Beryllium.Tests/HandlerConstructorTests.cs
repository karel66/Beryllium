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
        private readonly IConfigurationSection _section = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Beryllium:Filters:0:Target"] = "x" }).Build()
            .GetSection("Beryllium:Filters:0");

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

            WithSection handler = Assert.IsType<WithSection>(HandlerConstructor.Create(typeof(WithSection), services, this._section));

            Assert.Equal("x", handler.Section["Target"]);
        }

        [Fact]
        public void A_second_constructor_that_takes_the_section_does_not_break_the_one_the_service_can_call()
        {
            using ServiceProvider services = Services();

            TestConstructor handler = Assert.IsType<TestConstructor>(HandlerConstructor.Create(typeof(TestConstructor), services, this._section));

            Assert.True(handler.Production);
        }

        [Fact]
        public void The_widest_constructor_the_service_can_call_is_used()
        {
            using ServiceProvider services = Services();

            TwoUsable handler = Assert.IsType<TwoUsable>(HandlerConstructor.Create(typeof(TwoUsable), services, this._section));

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
                Filters = [new MonitoredSearch { Name = "users", BaseDn = "o=org", Assembly = TestPlugin.Name }],
            };

            // EchoHandler takes ILogger<EchoHandler>, which this service provider lacks.
            using ServiceProvider bare = new ServiceCollection().BuildServiceProvider();
            string failure = Assert.Single(new SettingsValidator(null, bare.GetRequiredService<IServiceProviderIsService>()).Validate(null, options).Failures!);

            Assert.StartsWith("Beryllium:Filters:0:Assembly (filter \"users\"): ", failure);
            Assert.Contains("ILogger", failure);
            using ServiceProvider services = Services();
            Assert.True(new SettingsValidator(null, services.GetRequiredService<IServiceProviderIsService>()).Validate(null, options).Succeeded);
        }

        [Fact]
        public void The_plugin_names_the_handler_in_the_log()
        {
            PluginFilterHandler handler = new(new MonitoredSearch { Name = "users", BaseDn = "o=org", Assembly = TestPlugin.Name },
                new WithSection(this._section), new BerylliumOptions(), Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginFilterHandler>.Instance);

            Assert.Equal(typeof(WithSection).FullName, ((IFilterHandler)handler).Name);
            Assert.Equal(nameof(Other), ((IFilterHandler)new Other()).Name);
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