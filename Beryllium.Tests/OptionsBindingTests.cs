using System.Globalization;

using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests
{
    public sealed class OptionsBindingTests
    {
        private static BerylliumOptions Bind(Dictionary<string, string?> values)
        {
            BerylliumOptions options = new();
            new ConfigurationBuilder().AddInMemoryCollection(values).Build()
                .GetSection(BerylliumOptions.SectionName).Bind(options);
            return options;
        }

        [Fact]
        public void Unconfigured_lists_fall_back_to_defaults()
        {
            BerylliumOptions options = Bind([]);

            Assert.Equal(BerylliumOptions.DefaultEventTypes, options.EffectiveEventTypes);
            Assert.Equal(BerylliumOptions.DefaultPasswordAttributes, options.EffectivePasswordAttributes);
        }

        [Fact]
        public void Configured_event_types_replace_the_defaults_and_accept_names_or_numbers()
        {
            BerylliumOptions options = Bind(new()
            {
                ["Beryllium:EventTypes:0"] = "AddValue",
                ["Beryllium:EventTypes:1"] = "214",
            });

            Assert.Equal([EdirEventType.AddValue, (EdirEventType)214], options.EffectiveEventTypes);
        }

        [Fact]
        public void Drivers_bind_scope_and_change_type_flags()
        {
            BerylliumOptions options = Bind(new()
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:Filter:BaseDn"] = "ou=users,o=xiam",
                ["Beryllium:Drivers:0:Filter:Scope"] = "OneLevel",
                ["Beryllium:Drivers:0:ChangeTypes"] = "Add, Modify, PasswordChange",
            });

            DriverOptions driver = Assert.Single(options.Drivers);
            Assert.Equal(SearchScope.OneLevel, driver.Filter.Scope);
            Assert.Equal(ChangeTypes.Add | ChangeTypes.Modify | ChangeTypes.PasswordChange, driver.ChangeTypes);
            Assert.Empty(driver.Filter.ObjectClass);
        }

        [Fact]
        public void ObjectClass_binds_as_a_list()
        {
            BerylliumOptions options = Bind(new()
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:Filter:ObjectClass:0"] = "inetOrgPerson",
                ["Beryllium:Drivers:0:Filter:ObjectClass:1"] = "Person",
            });

            Assert.Equal(["inetOrgPerson", "Person"], Assert.Single(options.Drivers).Filter.ObjectClass);
        }

        private static Dictionary<string, string?> Minimal(params (string Key, string Value)[] more)
        {
            Dictionary<string, string?> values = new()
            {
                ["Beryllium:Host"] = "ldap.example.org",
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:Filter:BaseDn"] = "ou=users,o=org",
                ["Beryllium:Drivers:0:HandlerAssembly"] = TestPlugin.Assembly,
                ["Beryllium:Drivers:0:HandlerClass"] = TestPlugin.Class,
            };
            foreach ((string key, string value) in more)
            {
                values[key] = value;
            }
            return values;
        }

        [Fact]
        public void The_shipped_connection_settings_are_valid()
        {
            Assert.True(new SettingsValidator().Validate(null, Bind(Minimal())).Succeeded);
        }

        [Theory]
        [InlineData("Port", 0, "Beryllium:Port: 0 is not between 1 and 65535.")]
        [InlineData("Port", 65536, "Beryllium:Port: 65536 is not between 1 and 65535.")]
        [InlineData("ConnectTimeoutSeconds", 0, "Beryllium:ConnectTimeoutSeconds: 0 is not between 1 and 3600.")]
        [InlineData("KeepAliveSeconds", -1, "Beryllium:KeepAliveSeconds: -1 is not between 0 and 86400.")]
        [InlineData("ReconnectDelaySeconds", 0, "Beryllium:ReconnectDelaySeconds: 0 is not between 1 and 86400.")]
        [InlineData("MaxReconnectDelaySeconds", 4, "Beryllium:MaxReconnectDelaySeconds: 4 is not between ReconnectDelaySeconds (5) and 86400.")]
        public void Connection_settings_out_of_range_are_refused_at_startup(string setting, int value, string expected)
        {
            BerylliumOptions options = Bind(Minimal(($"Beryllium:{setting}", value.ToString(CultureInfo.InvariantCulture))));

            Assert.Equal(expected, Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Fact]
        public void Spaces_around_the_pending_events_folder_are_not_part_of_it()
        {
            string folder = Path.Combine(Path.GetTempPath(), "pending");

            Assert.Equal(folder, new BerylliumOptions { PendingEventsDirectory = $" {folder} " }.EffectivePendingEventsDirectory);
        }

        [Fact]
        public void A_pending_events_folder_no_path_can_name_is_refused_at_startup()
        {
            BerylliumOptions options = Bind(Minimal(("Beryllium:PendingEventsDirectory", "C:\\Data|Pending")));

            Assert.StartsWith("Beryllium:PendingEventsDirectory ", Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Theory]
        [InlineData("users ")]
        [InlineData(" users")]
        public void A_driver_name_with_spaces_around_it_is_refused_at_startup(string name)
        {
            // The trace file is found by the name without the spaces, the log lines carry it with them.
            BerylliumOptions options = Bind(Minimal(("Beryllium:Drivers:0:Name", name)));

            Assert.Contains(new SettingsValidator().Validate(null, options).Failures ?? [], f => f.Contains("spaces", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("userPassword ")]
        [InlineData(" userPassword")]
        [InlineData("")]
        [InlineData(";binary")]
        public void A_password_attribute_that_is_blank_or_has_spaces_around_it_is_refused_at_startup(string attribute)
        {
            // It would match no attribute, so the values of the one meant would be reported, logged and spooled.
            BerylliumOptions options = Bind(Minimal(("Beryllium:PasswordAttributes:0", attribute)));

            Assert.Contains(new SettingsValidator().Validate(null, options).Failures ?? [], f => f.Contains("PasswordAttributes", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData("userPassword", true)]
        [InlineData("USERPASSWORD;binary", true)]
        [InlineData("userPassword ;binary", true)]
        [InlineData("2.5.4.35", true)]
        [InlineData("2.5.4.35;binary", true)]
        [InlineData("mail", false)]
        [InlineData("userPasswordHint", false)]
        public void Password_attributes_match_with_options_spaces_and_the_userPassword_OID(string attribute, bool password)
        {
            Assert.Equal(password, new BerylliumOptions().IsPasswordAttribute(attribute));
            Assert.Equal(password, new BerylliumOptions { PasswordAttributes = ["userPassword"] }.IsPasswordAttribute(attribute));
            Assert.Equal(password, new BerylliumOptions { PasswordAttributes = ["2.5.4.35"] }.IsPasswordAttribute(attribute));
            Assert.Equal(password, new BerylliumOptions { PasswordAttributes = ["userPassword;binary"] }.IsPasswordAttribute(attribute));
        }

        [Fact]
        public void A_base_dn_that_is_not_a_dn_is_refused_at_startup()
        {
            BerylliumOptions options = Bind(Minimal(("Beryllium:Drivers:0:Filter:BaseDn", "users")));

            Assert.Equal("Beryllium:Drivers:0:Filter:BaseDn (driver \"users\"): \"users\" is not an LDAP DN (ou=unit,o=org).",
                Assert.Single(new SettingsValidator().Validate(null, options).Failures!));
        }

        [Theory]
        [InlineData("WriterAccount", "Dn")]
        [InlineData("WriterAccount", "Pasword")]
        [InlineData("Credentials", "UserDn")]
        public void A_misspelt_account_setting_is_refused_at_startup(string account, string key)
        {
            Dictionary<string, string?> values = Minimal(($"Beryllium:{account}:{key}", "cn=a1,o=sys"));
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            string failure = Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, Bind(values)).Failures!);

            Assert.Equal($"Beryllium:{account}:{key} is not a setting; the section has only User, Password.", failure);
        }

        /// <summary>It binds to nothing, so the default would quietly be used.</summary>
        [Theory]
        [InlineData("Beryllium:Prot")]
        [InlineData("Beryllium:Filters:0:Name")]
        [InlineData("Beryllium:WriterDn")] // read by the service, but not a setting
        [InlineData("Beryllium:Pool:MaxConection")]
        [InlineData("Beryllium:Metrics:OtlpEndPiont")]
        [InlineData("Beryllium:IdPolicies:Container")]
        [InlineData("Beryllium:Encryption:Certificate")]
        public void A_misspelt_setting_is_refused_in_every_section(string key)
        {
            Dictionary<string, string?> values = Minimal((key, "5"));
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            string failure = Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, Bind(values)).Failures!);

            Assert.StartsWith(string.Join(':', key.Split(':').Take(key.Contains("Filters") ? 2 : 3)) + " is not a setting; the section has only ", failure);
        }

        [Fact]
        public void The_shipped_settings_file_has_only_settings_there_are()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).AddInMemoryCollection(Minimal()).Build();
            BerylliumOptions options = configuration.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>()!;

            Assert.Null(new SettingsValidator(configuration: configuration).Validate(null, options).Failures);
        }

        [Theory]
        [InlineData("Beryllium:Handlers:MaxRetryDelay", "Beryllium:Handlers:MaxRetryDelay is not a setting; the section has only MaxRetryDelaySeconds.")]
        [InlineData("Beryllium:Handlers", "Beryllium:Handlers is a value; it is a section with MaxRetryDelaySeconds.")]
        public void A_misspelt_handlers_setting_is_refused_at_startup(string key, string expected)
        {
            Dictionary<string, string?> values = Minimal((key, "60"));
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            Assert.Equal(expected, Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, Bind(values)).Failures!));
        }

        [Theory]
        [InlineData("WriterAccount")]
        [InlineData("Credentials")]
        public void An_account_given_as_a_value_is_refused_at_startup(string account)
        {
            Dictionary<string, string?> values = Minimal(($"Beryllium:{account}", "cn=a1,o=sys"));
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();

            string failure = Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, Bind(values)).Failures!);

            Assert.Equal($"Beryllium:{account} is a value; it is a section with User, Password.", failure);
        }

        [Fact]
        public void The_assembly_and_handler_settings_bind_from_configuration()
        {
            BerylliumOptions options = new();
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Drivers:0:HandlerAssembly"] = @"C:\Handlers\Acme.Handlers.dll",
                ["Beryllium:Drivers:0:HandlerClass"] = "Acme.Handlers.UserHandler",
                ["Beryllium:Handlers:MaxRetryDelaySeconds"] = "60",
            }).Build().GetSection(BerylliumOptions.SectionName).Bind(options);

            DriverOptions driver = Assert.Single(options.Drivers);
            Assert.Equal(60, options.Handlers.MaxRetryDelaySeconds);
            Assert.Equal(@"C:\Handlers\Acme.Handlers.dll", driver.HandlerAssembly);
            Assert.Equal("users → Acme.Handlers.UserHandler", driver.ToString());
        }

        [Fact]
        public void The_pending_events_folder_may_hold_environment_variables()
        {
            BerylliumOptions options = new() { PendingEventsDirectory = @"%TEMP%\beryllium-pending" };

            Assert.Equal(Path.GetFullPath(Path.Combine(Environment.GetEnvironmentVariable("TEMP")!, "beryllium-pending")), options.EffectivePendingEventsDirectory);
        }
    }
}