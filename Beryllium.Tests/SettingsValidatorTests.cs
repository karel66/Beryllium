using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Beryllium.Tests
{
    public sealed class SettingsValidatorTests
    {
        private static FilterOptions Users(string? assembly = null, string name = "users") => new() { Name = name, BaseDn = "ou=users,o=xiam", HandlerAssembly = assembly ?? TestPlugin.Assembly, HandlerClass = TestPlugin.Class };

        [Fact]
        public void The_validator_reports_every_filter()
        {
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [Users(assembly: "Missing.One"), Users(name: "staff", assembly: "Missing.Two")] };
            ValidateOptionsResult result = new SettingsValidator().Validate(null, options);
            Assert.True(result.Failed);
            Assert.Equal(2, result.Failures!.Count());
        }

        [Theory]
        [InlineData("users")]
        [InlineData("Users")] // the trace files and pending.db tell filters apart by name
        public void Filters_with_the_same_name_are_refused(string second)
        {
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [Users(), Users(name: second)] };

            Assert.Equal("Names in Beryllium:Filters must be unique.", Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(FilterOptions.MaxWorkers + 1)]
        public void A_number_of_workers_out_of_range_is_refused(int workers)
        {
            FilterOptions filter = Users();
            filter.Workers = workers;
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [filter] };

            Assert.Equal($"Beryllium:Filters:0:Workers (filter \"users\"): {workers} is not between 1 and 32.",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Theory]
        [InlineData("ou=ids,o=Beryllium", true)]
        [InlineData("", true)] // an error only when a handler takes the generator
        [InlineData("ids.Beryllium", false)]
        public void The_container_of_the_id_policies_must_be_an_LDAP_DN(string container, bool accepted)
        {
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [Users()], IdPolicies = { ContainerDn = container } };

            ValidateOptionsResult result = new SettingsValidator().Validate(null, options);

            Assert.Equal(accepted, result.Succeeded);
            Assert.Equal(accepted ? 0 : 1, result.Failures?.Count(f => f.StartsWith($"Beryllium:IdPolicies: ContainerDn \"{container}\"", StringComparison.Ordinal)) ?? 0);
        }

        [Fact]
        public void A_handler_that_takes_the_generator_stops_the_service_without_a_container()
        {
            FilterOptions filter = Users();
            filter.HandlerAssembly = typeof(IdGeneratorTests).Assembly.Location;
            filter.HandlerClass = typeof(IdGeneratorTests.WithGenerator).FullName;
            ServiceCollection services = new();
            new Startup(new ConfigurationBuilder().Build(), new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
                .ConfigureBeryllium(services);
            using ServiceProvider provider = services.BuildServiceProvider();
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Filters = [filter],
                WriterAccount = new Credentials { User = "cn=a1,o=sys", Password = ProtectedPassword.Protect("pw", [TestCertificates.Default]) },
            };
            SettingsValidator validator = new(null, provider.GetRequiredService<IServiceProviderIsService>());
            Assert.True(validator.Validate(null, options).Succeeded); // the container has a default

            options.IdPolicies.ContainerDn = "";
            string problem = Assert.Single(validator.Validate(null, options).Failures!);

            Assert.StartsWith("Beryllium:Filters:0:HandlerClass (filter \"users\")", problem);
            Assert.Contains("Beryllium:IdPolicies:ContainerDn", problem);
        }

        [Fact]
        public void The_monitor_account_and_its_password_are_checked()
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Credentials = new Credentials { User = "cn=admin,ou=users,o=sys", Password = "plain" },
                Filters = [Users()],
            };
            string problem = Assert.Single(new SettingsValidator().Validate(null, options).Failures!);
            Assert.StartsWith("Beryllium:Credentials (monitor account): Password cannot be decrypted", problem);

            options.Credentials.Password = null;
            Assert.Contains("Beryllium__Credentials__Password", Assert.Single(new SettingsValidator().Validate(null, options).Failures!));

            options.Credentials = null; // anonymous
            Assert.True(new SettingsValidator().Validate(null, options).Succeeded);
        }

        [Theory]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("inetOrgPerson ")]
        public void An_object_class_that_matches_no_entry_is_refused(string objectClass)
        {
            FilterOptions filter = Users();
            filter.ObjectClass = ["Person", objectClass];
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [filter] };

            Assert.StartsWith("Beryllium:Filters:0:ObjectClass (filter \"users\"): names must not be blank",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Fact]
        public void Object_classes_on_a_filter_for_password_changes_only_are_refused()
        {
            // A ChangePassword event names no class, so the filter would never report anything.
            FilterOptions filter = Users();
            filter.ObjectClass = ["inetOrgPerson"];
            filter.ChangeTypes = ChangeTypes.PasswordChange;
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [filter] };

            Assert.StartsWith("Beryllium:Filters:0:ObjectClass (filter \"users\"): a filter for password changes only",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));

            filter.ChangeTypes = ChangeTypes.PasswordChange | ChangeTypes.Add;
            Assert.True(new SettingsValidator().Validate(null, options).Succeeded);
        }

        [Fact]
        public void An_object_class_given_as_one_value_is_refused_since_it_would_bind_to_nothing()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Host"] = "ldap.test",
                ["Beryllium:Filters:0:Name"] = "users",
                ["Beryllium:Filters:0:BaseDn"] = "ou=users,o=x",
                ["Beryllium:Filters:0:HandlerAssembly"] = TestPlugin.Assembly,
                ["Beryllium:Filters:0:HandlerClass"] = TestPlugin.Class,
                ["Beryllium:Filters:0:ObjectClass"] = "inetOrgPerson",
            }).Build();
            BerylliumOptions options = configuration.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>()!;

            Assert.Equal("Beryllium:Filters:0:ObjectClass is a value; it is a list of class names, e.g. [ \"inetOrgPerson\" ].",
                Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, options).Failures!));
        }

        private static IEnumerable<string> Failures(BerylliumOptions options, IConfiguration? configuration = null) =>
            new SettingsValidator(configuration: configuration).Validate(null, options).Failures ?? [];

        private static BerylliumOptions Valid(FilterOptions? filter = null) => new() { Host = "ldap.test", Filters = [filter ?? Users()] };

        [Theory]
        [InlineData("Filters:0:Attributes", "mail", "attribute names")]
        [InlineData("IgnoredAttributes", "loginTime", "attribute names")]
        [InlineData("PasswordAttributes", "userPassword", "attribute names")]
        [InlineData("EventTypes", "AddValue", "event types")]
        public void Any_list_given_as_one_value_is_refused(string key, string value, string of)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Filters:0:Name"] = "users",
                [$"Beryllium:{key}"] = value,
            }).Build();

            Assert.Equal($"Beryllium:{key} is a value; it is a list of {of}, e.g. [ \"{value}\" ].", Assert.Single(Failures(Valid(), configuration)));
        }

        [Theory]
        [InlineData("0,1", true)]
        [InlineData("1", false)]
        [InlineData("0,2", false)]
        [InlineData("users", false)]
        public void Filters_must_be_numbered_from_0_without_gaps(string keys, bool valid)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
                keys.Split(',').Select(static k => KeyValuePair.Create<string, string?>($"Beryllium:Filters:{k}:Name", "f" + k))).Build();

            Assert.Equal(valid, !Failures(Valid(), configuration).Any());
        }

        [Fact]
        public void Attribute_names_that_match_nothing_are_refused()
        {
            FilterOptions filter = Users();
            filter.Attributes = ["mail", " title"];
            BerylliumOptions options = Valid(filter);
            Assert.StartsWith("Beryllium:Filters:0:Attributes (filter \"users\"): names must not be blank", Assert.Single(Failures(options)));

            filter.Attributes = ["*"];
            options.IgnoredAttributes = [""];
            Assert.StartsWith("Beryllium:IgnoredAttributes: names must not be blank", Assert.Single(Failures(options)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(64)]
        [InlineData(65)]
        public void Change_types_that_are_none_or_unknown_are_refused(int changeTypes)
        {
            FilterOptions filter = Users();
            filter.ChangeTypes = (ChangeTypes)changeTypes;
            Assert.StartsWith("Beryllium:Filters:0:ChangeTypes (filter \"users\")", Assert.Single(Failures(Valid(filter))));
        }

        [Fact]
        public void Unknown_enum_values_are_refused()
        {
            FilterOptions filter = Users();
            filter.Scope = (SearchScope)7;
            Assert.StartsWith("Beryllium:Filters:0:Scope (filter \"users\"): 7 is not one of Base, OneLevel, Subtree", Assert.Single(Failures(Valid(filter))));

            Assert.Empty(new FileLoggingOptions().Problems());
            Assert.StartsWith("FileLogging:MinimumLevel: 9", Assert.Single(new FileLoggingOptions { MinimumLevel = (Serilog.Events.LogEventLevel)9 }.Problems()));
            Assert.StartsWith("FileLogging:RollingInterval: 9", Assert.Single(new FileLoggingOptions { RollingInterval = (Serilog.RollingInterval)9 }.Problems()));
        }

        [Theory]
        [InlineData("0123456789abcdef0123456789ABCDEF01234567", true)]
        [InlineData("\u200e01 23 45 67 89 ab cd ef 01 23 45 67 89 ab cd ef 01 23 45 67", true)]
        [InlineData("01-23-45-67-89-ab-cd-ef-01-23:45:67:89:ab:cd:ef:01:23:45:67", true)]
        [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", false)] // SHA-256
        [InlineData("0123456789abcdef0123456789abcdef0123456x", false)]
        public void The_pinned_thumbprint_must_be_one(string thumbprint, bool valid)
        {
            BerylliumOptions options = Valid();
            options.TrustedCertificateThumbprint = thumbprint;

            if (valid)
            {
                Assert.Empty(Failures(options));
                Assert.Equal("0123456789abcdef0123456789abcdef01234567", ProtectedPassword.NormalizeThumbprint(thumbprint), ignoreCase: true);
            }
            else
            {
                Assert.StartsWith("Beryllium:TrustedCertificateThumbprint: ", Assert.Single(Failures(options)));
            }
        }

        [Fact]
        public void A_bind_that_would_be_refused_for_sending_the_password_unencrypted_stops_the_service()
        {
            string password = ProtectedPassword.Protect("secret", [TestCertificates.Default]);
            BerylliumOptions options = Valid();
            options.UseSsl = false;
            Assert.Empty(Failures(options)); // anonymous

            options.WriterAccount = new Credentials { User = "cn=a1,o=sys" };
            Assert.Empty(Failures(options)); // never binds
            options.WriterAccount.Password = password;
            Assert.StartsWith("Beryllium:UseSsl and Beryllium:UseStartTls are both off", Assert.Single(Failures(options)));

            options.WriterAccount = null;
            options.Credentials = new Credentials { User = "cn=admin,o=sys", Password = password };
            Assert.Single(Failures(options));
            options.AllowCleartextBind = true;
            Assert.Empty(Failures(options));
            options.AllowCleartextBind = false;
            options.UseStartTls = true;
            Assert.Empty(Failures(options));
        }
    }
}