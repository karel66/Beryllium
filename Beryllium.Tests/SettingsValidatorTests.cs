using Beryllium.Options;

using Microsoft.Extensions.Configuration;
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
                ["Beryllium:Filters:0:Assembly"] = TestPlugin.Name,
                ["Beryllium:Filters:0:ObjectClass"] = "inetOrgPerson",
            }).Build();
            BerylliumOptions options = configuration.GetSection(BerylliumOptions.SectionName).Get<BerylliumOptions>()!;

            Assert.Equal("Beryllium:Filters:0:ObjectClass is a value; it is a list of class names, e.g. [ \"inetOrgPerson\" ].",
                Assert.Single(new SettingsValidator(configuration: configuration).Validate(null, options).Failures!));
        }
    }
}