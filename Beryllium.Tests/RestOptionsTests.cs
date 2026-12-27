using Beryllium.Drivers;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests
{
    /// <summary>The <c>Rest</c> section of a driver, as the service checks it before any handler is made.</summary>
    public sealed class RestOptionsTests
    {
        private const string Thumbprint = "0123456789ABCDEF0123456789abcdef01234567";

        private static IConfiguration Settings(params (string Key, string? Value)[] rest)
        {
            return new ConfigurationBuilder().AddInMemoryCollection(
            [
                new("Beryllium:Host", "ldap.test"),
                new("Beryllium:Drivers:0:Name", "users"),
                new("Beryllium:Drivers:0:Filter:BaseDn", "ou=users,o=x"),
                new("Beryllium:Drivers:0:HandlerAssembly", TestPlugin.Assembly),
                new("Beryllium:Drivers:0:HandlerClass", TestPlugin.Class),
                .. rest.Select(static s => KeyValuePair.Create($"Beryllium:Drivers:0:{s.Key}", s.Value)),
            ]).Build();
        }

        private static IEnumerable<string> Failures(IConfiguration settings)
        {
            BerylliumOptions options = settings.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>()!;
            return new SettingsValidator(configuration: settings).Validate(null, options).Failures ?? [];
        }

        [Fact]
        public void The_section_binds_in_any_case()
        {
            IConfiguration settings = Settings(("REST:Target", "https://idm.example/api"), ("REST:ClientCertificateThumbprint", Thumbprint), ("REST:TrustedCertificateThumbprint", ""));

            RestOptions rest = Assert.Single(settings.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>()!.Drivers).Rest!;

            Assert.Equal(("https://idm.example/api", Thumbprint, ""), (rest.Target, rest.ClientCertificateThumbprint, rest.TrustedCertificateThumbprint));
            Assert.Empty(Failures(settings));
        }

        [Fact]
        public void A_driver_needs_no_section() => Assert.Empty(Failures(Settings()));

        /// <summary>Both the service and the handler check the section; what one refuses, the other must too.</summary>
        [Theory]
        [InlineData("Target", null)]
        [InlineData("Target", "idm.example")]
        [InlineData("Target", "ldaps://idm.example")]
        [InlineData("Target", "https://bob:Secret@idm.example/api")]
        [InlineData("Target", "https://idm.example/api?key=Secret")]
        [InlineData("Target", "https://idm.example/api#Secret")]
        [InlineData("Target", "http://idm.example")] // with a certificate
        [InlineData("ClientCertificateThumbprint", "12 34")]
        [InlineData("TrustedCertificateThumbprint", "12 34")]
        [InlineData("ClientCertificateThumprint", Thumbprint)] // misspelt
        [InlineData("ClientCertificateThumbprint:0", Thumbprint)] // a list
        [InlineData("TrustedCertificateThumbprint:0", Thumbprint)]
        [InlineData("TrustedCertificateThumbprint:Value", Thumbprint)] // a section
        public void A_wrong_setting_is_named_as_the_handler_would(string name, string? value)
        {
            Dictionary<string, string?> rest = new() { ["Target"] = "https://idm.example", [name.StartsWith("Trusted", StringComparison.Ordinal) ? "ClientCertificateThumbprint" : "TrustedCertificateThumbprint"] = name.Contains(':') ? "" : Thumbprint, [name] = value };
            IConfiguration settings = Settings([.. rest.Select(static s => ($"Rest:{s.Key}", s.Value))]);

            // A list in place of a value makes .NET leave out the whole driver, so that there is none is reported too.
            string problem = Assert.Single(Failures(settings), static p => p.StartsWith("Beryllium:Drivers:0:Rest:", StringComparison.Ordinal));

            name = name.Split(':')[0];
            Assert.StartsWith($"Beryllium:Drivers:0:Rest:{name}", problem);
            Assert.DoesNotContain("Secret", problem);
            InvalidOperationException handlers = Assert.Throws<InvalidOperationException>(() => RestSettings.Read(settings.GetSection("Beryllium:Drivers:0")));
            Assert.StartsWith($"Beryllium:Drivers:0:Rest:{name}", handlers.Message);
        }

        [Fact]
        public void A_driver_that_would_be_left_out_among_others_is_refused()
        {
            IConfiguration settings = Settings(("Rest:Target", "https://idm.example"), ("Rest:TrustedCertificateThumbprint:0", Thumbprint));
            foreach ((string key, string value) in new[] { ("Name", "groups"), ("Filter:BaseDn", "ou=groups,o=x"), ("HandlerAssembly", TestPlugin.Assembly), ("HandlerClass", TestPlugin.Class) })
            {
                settings[$"Beryllium:Drivers:1:{key}"] = value;
            }

            Assert.Equal("Beryllium:Drivers:0:Rest:TrustedCertificateThumbprint is a list or a section; it is one value.", Assert.Single(Failures(settings)));
        }

        [Fact]
        public void The_section_given_as_one_value_is_refused()
        {
            Assert.StartsWith("Beryllium:Drivers:0:Rest is a value; it is a section with Target", Assert.Single(Failures(Settings(("Rest", "https://idm.example")))));
        }

        [Theory]
        [InlineData("http://idm.example", "")] // plain http without certificates
        [InlineData("https://idm.example:8443/api/", "01 23 45 67 89 AB CD EF 01:23:45:67:89:ab:cd:ef-01-23-45-67")]
        public void What_the_handler_takes_the_service_takes(string target, string trusted)
        {
            IConfiguration settings = Settings(("Rest:Target", target), ("Rest:TrustedCertificateThumbprint", trusted), ("Rest:ClientCertificateThumbprint", " "));

            Assert.Empty(Failures(settings));
            _ = RestSettings.Read(settings.GetSection("Beryllium:Drivers:0"));
        }
    }
}