using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Beryllium.Tests
{
    public sealed class SettingsValidatorTests
    {
        private static DriverOptions Users(string? assembly = null, string name = "users") => new() { Name = name, Filter = { BaseDn = "ou=users,o=xiam" }, HandlerAssembly = assembly ?? TestPlugin.Assembly, HandlerClass = TestPlugin.Class };

        [Fact]
        public void The_validator_reports_every_driver()
        {
            BerylliumOptions options = new() { Host = "ldap.test", Drivers = [Users(assembly: "Missing.One"), Users(name: "staff", assembly: "Missing.Two")] };
            ValidateOptionsResult result = new SettingsValidator().Validate(null, options);
            Assert.True(result.Failed);
            Assert.Equal(2, result.Failures!.Count());
        }

        [Theory]
        [InlineData("users")]
        [InlineData("Users")] // the trace files and pending.db tell drivers apart by name
        public void Drivers_with_the_same_name_are_refused(string second)
        {
            BerylliumOptions options = new() { Host = "ldap.test", Drivers = [Users(), Users(name: second)] };

            Assert.Equal("Names in Beryllium:Drivers must be unique.", Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(DriverOptions.MaxWorkers + 1)]
        public void A_number_of_workers_out_of_range_is_refused(int workers)
        {
            DriverOptions driver = Users();
            driver.Workers = workers;
            BerylliumOptions options = new() { Host = "ldap.test", Drivers = [driver] };

            Assert.Equal($"Beryllium:Drivers:0:Workers (driver \"users\"): {workers} is not between 1 and 32.",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Theory]
        [InlineData("ou=ids,o=Beryllium", true)]
        [InlineData("", true)] // an error only when a handler takes the generator
        [InlineData("ids.Beryllium", false)]
        public void The_container_of_the_id_policies_must_be_an_LDAP_DN(string container, bool accepted)
        {
            BerylliumOptions options = new() { Host = "ldap.test", Drivers = [Users()], IdPolicies = { ContainerDn = container } };

            ValidateOptionsResult result = new SettingsValidator().Validate(null, options);

            Assert.Equal(accepted, result.Succeeded);
            Assert.Equal(accepted ? 0 : 1, result.Failures?.Count(f => f.StartsWith($"Beryllium:IdPolicies: ContainerDn \"{container}\"", StringComparison.Ordinal)) ?? 0);
        }

        [Fact]
        public void A_handler_that_takes_the_generator_stops_the_service_without_a_container()
        {
            DriverOptions driver = Users();
            driver.HandlerAssembly = typeof(IdGeneratorTests).Assembly.Location;
            driver.HandlerClass = typeof(IdGeneratorTests.WithGenerator).FullName;
            ServiceCollection services = new();
            new Startup(new ConfigurationBuilder().Build(), new Microsoft.Extensions.Hosting.Internal.HostingEnvironment(), AppContext.BaseDirectory)
                .ConfigureBeryllium(services);
            using ServiceProvider provider = services.BuildServiceProvider();
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Drivers = [driver],
                WriterAccount = new Credentials { User = "cn=a1,o=sys", Password = ProtectedPassword.Protect("pw", [TestCertificates.Default]) },
            };
            SettingsValidator validator = new(null, provider.GetRequiredService<IServiceProviderIsService>());
            Assert.True(validator.Validate(null, options).Succeeded); // the container has a default

            options.IdPolicies.ContainerDn = "";
            string problem = Assert.Single(validator.Validate(null, options).Failures!);

            Assert.StartsWith("Beryllium:Drivers:0:HandlerClass (driver \"users\")", problem);
            Assert.Contains("Beryllium:IdPolicies:ContainerDn", problem);
        }

        [Fact]
        public void The_monitor_account_and_its_password_are_checked()
        {
            BerylliumOptions options = new()
            {
                Host = "ldap.test",
                Credentials = new Credentials { User = "cn=admin,ou=users,o=sys", Password = "plain" },
                Drivers = [Users()],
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
            DriverOptions driver = Users();
            driver.Filter.ObjectClass = ["Person", objectClass];
            BerylliumOptions options = new() { Host = "ldap.test", Drivers = [driver] };

            Assert.StartsWith("Beryllium:Drivers:0:Filter:ObjectClass (driver \"users\"): names must not be blank",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Fact]
        public void Object_classes_on_a_driver_for_password_changes_only_are_refused()
        {
            // A ChangePassword event names no class, so the driver would never report anything.
            DriverOptions driver = Users();
            driver.Filter.ObjectClass = ["inetOrgPerson"];
            driver.ChangeTypes = ChangeTypes.PasswordChange;
            BerylliumOptions options = new() { Host = "ldap.test", Drivers = [driver] };

            Assert.StartsWith("Beryllium:Drivers:0:Filter:ObjectClass (driver \"users\"): a driver for password changes only",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));

            driver.ChangeTypes = ChangeTypes.PasswordChange | ChangeTypes.Add;
            Assert.True(new SettingsValidator().Validate(null, options).Succeeded);
        }

        [Fact]
        public void An_object_class_given_as_one_value_is_refused_since_it_would_bind_to_nothing()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Host"] = "ldap.test",
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:Filter:BaseDn"] = "ou=users,o=x",
                ["Beryllium:Drivers:0:HandlerAssembly"] = TestPlugin.Assembly,
                ["Beryllium:Drivers:0:HandlerClass"] = TestPlugin.Class,
                ["Beryllium:Drivers:0:Filter:ObjectClass"] = "inetOrgPerson",
            }).Build();
            BerylliumOptions options = configuration.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>()!;

            Assert.Equal("Beryllium:Drivers:0:Filter:ObjectClass is a value; it is a list, e.g. [ \"inetOrgPerson\" ].",
                Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, options).Failures!));
        }

        private static IEnumerable<string> Failures(BerylliumOptions options, IConfiguration? configuration = null) =>
            new SettingsValidator(configuration: configuration).Validate(null, options).Failures ?? [];

        private static BerylliumOptions Valid(DriverOptions? driver = null) => new() { Host = "ldap.test", Drivers = [driver ?? Users()] };

        [Theory]
        [InlineData("Drivers:0:Filter:Attributes", "mail")]
        [InlineData("IgnoredAttributes", "loginTime")]
        [InlineData("PasswordAttributes", "userPassword")]
        [InlineData("EventTypes", "AddValue")]
        public void Any_list_given_as_one_value_is_refused(string key, string value)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                [$"Beryllium:{key}"] = value,
            }).Build();

            Assert.Equal($"Beryllium:{key} is a value; it is a list, e.g. [ \"{value}\" ].", Assert.Single(Failures(Valid(), configuration)));
        }

        /// <summary>.NET binds none of these, and says nothing.</summary>
        [Theory]
        [InlineData("TrustedCertificateThumbprint:0", "TrustedCertificateThumbprint is a list or a section; it is one value.")]
        [InlineData("Port:Value", "Port is a list or a section; it is one value.")]
        [InlineData("WriterAccount:User:0", "WriterAccount:User is a list or a section; it is one value.")]
        [InlineData("Drivers:0:Filter:Scope:0", "Drivers:0:Filter:Scope is a list or a section; it is one value.")]
        [InlineData("PasswordAttributes:0:Name", "PasswordAttributes:0 is a list or a section; it is one value.")]
        [InlineData("EventTypes:0:0", "EventTypes:0 is a list or a section; it is one value.")]
        [InlineData("Encryption:Certificates:0:Name", "Encryption:Certificates:0 is a list or a section; it is one value.")]
        [InlineData("Drivers:0:Filter:ObjectClass:0:Name", "Drivers:0:Filter:ObjectClass:0 is a list or a section; it is one value.")]
        public void A_list_or_section_in_place_of_a_value_is_refused(string key, string problem)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                [$"Beryllium:{key}"] = "x",
            }).Build();

            Assert.Equal($"Beryllium:{problem}", Assert.Single(Failures(Valid(), configuration)));
        }

        [Theory]
        [InlineData("MinLevel", "FileLogging:MinLevel is not a setting; the section has only Directory, MinimumLevel, RollingInterval, RetainedFileCount, FileSizeLimitMB.")]
        [InlineData("Directory:0", "FileLogging:Directory is a list or a section; it is one value.")]
        public void Log_settings_that_would_bind_to_nothing_are_refused(string key, string problem)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection([KeyValuePair.Create<string, string?>($"FileLogging:{key}", "x")]).Build();

            Assert.Equal(problem, Assert.Single(Failures(Valid(), configuration)));
        }

        [Theory]
        [InlineData("0,1", true)]
        [InlineData("1", false)]
        [InlineData("0,2", false)]
        [InlineData("users", false)]
        public void Drivers_must_be_numbered_from_0_without_gaps(string keys, bool valid)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(
                keys.Split(',').Select(static k => KeyValuePair.Create<string, string?>($"Beryllium:Drivers:{k}:Name", "f" + k))).Build();

            Assert.Equal(valid, !Failures(Valid(), configuration).Any());
        }

        [Theory]
        [InlineData("Filter:Scop", "Beryllium:Drivers:0:Filter:Scop is not a setting; the section has only BaseDn, Scope, ObjectClass, Attributes.")]
        [InlineData("Filter:ObjectClasses:0", "Beryllium:Drivers:0:Filter:ObjectClasses is not a setting; the section has only BaseDn, Scope, ObjectClass, Attributes.")]
        [InlineData("Filter", "Beryllium:Drivers:0:Filter is a value; it is a section with BaseDn, Scope, ObjectClass, Attributes.")]
        [InlineData("BaseDn", "Beryllium:Drivers:0:BaseDn belongs in the driver's Filter section: Beryllium:Drivers:0:Filter:BaseDn.")]
        [InlineData("Scope", "Beryllium:Drivers:0:Scope belongs in the driver's Filter section: Beryllium:Drivers:0:Filter:Scope.")]
        [InlineData("ObjectClass:0", "Beryllium:Drivers:0:ObjectClass belongs in the driver's Filter section: Beryllium:Drivers:0:Filter:ObjectClass.")]
        [InlineData("Attributes:0", "Beryllium:Drivers:0:Attributes belongs in the driver's Filter section: Beryllium:Drivers:0:Filter:Attributes.")]
        public void Filter_settings_that_would_bind_to_nothing_are_refused(string key, string problem)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                [$"Beryllium:Drivers:0:{key}"] = "x",
            }).Build();

            Assert.Equal(problem, Assert.Single(Failures(Valid(), configuration)));
        }

        [Fact]
        public void A_drivers_own_settings_are_not_checked()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:Filter:BaseDn"] = "o=x",
                ["Beryllium:Drivers:0:Target"] = "https://idm.example/users",
            }).Build();

            Assert.Empty(Failures(Valid(), configuration));
        }

        [Fact]
        public void Attribute_names_that_match_nothing_are_refused()
        {
            DriverOptions driver = Users();
            driver.Filter.Attributes = ["mail", " title"];
            BerylliumOptions options = Valid(driver);
            Assert.StartsWith("Beryllium:Drivers:0:Filter:Attributes (driver \"users\"): names must not be blank", Assert.Single(Failures(options)));

            driver.Filter.Attributes = ["*"];
            options.IgnoredAttributes = [""];
            Assert.StartsWith("Beryllium:IgnoredAttributes: names must not be blank", Assert.Single(Failures(options)));
        }

        [Theory]
        [InlineData(0)]
        [InlineData(64)]
        [InlineData(65)]
        public void Change_types_that_are_none_or_unknown_are_refused(int changeTypes)
        {
            DriverOptions driver = Users();
            driver.ChangeTypes = (ChangeTypes)changeTypes;
            Assert.StartsWith("Beryllium:Drivers:0:ChangeTypes (driver \"users\")", Assert.Single(Failures(Valid(driver))));
        }

        [Fact]
        public void Unknown_enum_values_are_refused()
        {
            DriverOptions driver = Users();
            driver.Filter.Scope = (SearchScope)7;
            Assert.StartsWith("Beryllium:Drivers:0:Filter:Scope (driver \"users\"): 7 is not one of Base, OneLevel, Subtree", Assert.Single(Failures(Valid(driver))));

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