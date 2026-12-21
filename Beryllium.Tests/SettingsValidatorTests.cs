using Beryllium.Options;

using Microsoft.Extensions.Options;

namespace Beryllium.Tests
{
    public sealed class SettingsValidatorTests
    {
        private static FilterOptions Users(string? assembly = TestPlugin.Name, string name = "users") => new() { Name = name, BaseDn = "ou=users,o=xiam", Assembly = assembly };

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
    }
}