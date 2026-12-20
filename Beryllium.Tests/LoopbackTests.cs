using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Beryllium.Tests
{
    public sealed class LoopbackTests
    {
        private const string Account = "cn=sync-users,ou=services,o=xiam";

        private static MonitoredSearch Users(string? assembly = TestPlugin.Name, string name = "users") => new() { Name = name, BaseDn = "ou=users,o=xiam", Assembly = assembly };

        [Theory]
        [InlineData(Account, true)]
        [InlineData("CN=Sync-Users, OU=Services, O=XIAM", true)] // case and spaces do not matter
        [InlineData("cn=admin,ou=services,o=xiam", false)]
        [InlineData("cn=sync-users,ou=other,o=xiam", false)]
        [InlineData(null, false)]
        [InlineData("", false)]
        public void Changes_by_the_writer_account_are_recognised(string? perpetrator, bool own) =>
            Assert.Equal(own, EventMonitor.IsWriterChange(DN.Normalize(Account), perpetrator));

        [Fact]
        public void Without_a_writer_account_nothing_is_skipped() => Assert.False(EventMonitor.IsWriterChange(null, Account));

        [Fact]
        public void A_protected_password_decrypts_only_to_itself()
        {
            string value = ProtectedPassword.Protect("pä$$ wörd", [TestCertificates.Default]);
            Assert.NotEqual(value, ProtectedPassword.Protect("pä$$ wörd", [TestCertificates.Default])); // a new content key every time
            Assert.Equal("pä$$ wörd", ProtectedPassword.Unprotect(value));
            Assert.Throws<InvalidOperationException>(() => ProtectedPassword.Unprotect("pä$$ wörd"));
        }

        [Fact]
        public void The_protect_command_writes_a_value_that_decrypts_to_the_password()
        {
            StringWriter output = new();
            StringWriter error = new();

            int exit = Program.Protect(new StringReader("s3cr3t\n"), output, error, interactive: false, [TestCertificates.Default]);

            Assert.Equal(0, exit);
            string value = output.ToString().Trim();
            Assert.DoesNotContain("s3cr3t", value);
            Assert.Equal("s3cr3t", ProtectedPassword.Unprotect(value));
            Assert.Equal(1, Program.Protect(new StringReader(""), new StringWriter(), error, interactive: false, [TestCertificates.Default]));
        }

        [Fact]
        public void The_validator_reports_every_filter()
        {
            BerylliumOptions options = new() { Host = "ldap.test", Filters = [Users(assembly: "Missing.One"), Users(name: "staff", assembly: "Missing.Two")] };
            ValidateOptionsResult result = new SettingsValidator().Validate(null, options);
            Assert.True(result.Failed);
            Assert.Equal(2, result.Failures!.Count());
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

        [Fact]
        public void The_assembly_and_handler_settings_bind_from_configuration()
        {
            BerylliumOptions options = new();
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Filters:0:Name"] = "users",
                ["Beryllium:Filters:0:Assembly"] = "Acme.Handlers",
                ["Beryllium:Handlers:MaxRetryDelaySeconds"] = "60",
            }).Build().GetSection(BerylliumOptions.SectionName).Bind(options);

            MonitoredSearch filter = Assert.Single(options.Filters);
            Assert.Equal(60, options.Handlers.MaxRetryDelaySeconds);
            Assert.Equal("Handlers", options.Handlers.Path);
            Assert.Equal("users → Acme.Handlers", filter.ToString());
        }
    }
}