using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Beryllium.Tests
{
    public class FilterAccountTests
    {
        private const string Seed = RequestSignerTests.TestSeed;

        private static MonitoredSearch Filter(string name, string? user, string? password = null, int workers = 1) => new()
        {
            Name = name,
            BaseDn = "o=org",
            Url = "https://idm.example/" + name,
            Workers = workers,
            Account = new Credentials { User = user, Password = password },
        };

        private static string Protected(string password) => ProtectedPassword.Protect(password, [TestCertificates.Default]);

        private static IReadOnlyList<string> Problems(params MonitoredSearch[] filters) =>
            new SettingsValidator().Validate(null, new BerylliumOptions { Filters = [.. filters], Rest = { Seed = Seed } }).Failures?.ToList() ?? [];

        [Fact]
        public void An_account_without_a_password_is_for_loopback_only()
        {
            MonitoredSearch filter = Filter("users", "cn=a1,o=sys");

            Assert.Empty(Problems(filter));
            Assert.True(filter.HasServiceAccount);
            Assert.False(filter.CanWriteBack);
        }

        [Fact]
        public void An_account_with_a_password_can_write_back()
        {
            MonitoredSearch filter = Filter("users", "cn=a1,o=sys", Protected("pw"));

            Assert.Empty(Problems(filter));
            Assert.True(filter.CanWriteBack);
        }

        [Fact]
        public void A_password_without_a_user_or_one_that_does_not_decrypt_is_rejected()
        {
            Assert.Contains(Problems(Filter("users", null, Protected("pw"))),
                static p => p.StartsWith("Beryllium:Filters:0:Account (filter \"users\") has a Password but no User", StringComparison.Ordinal));
            Assert.Contains(Problems(Filter("users", "cn=a1,o=sys", "plain")),
                static p => p.Contains("Password cannot be decrypted", StringComparison.Ordinal));
        }

        [Fact]
        public void Filters_sharing_an_account_must_agree_on_its_password()
        {
            string conflict = Assert.Single(Problems(
                Filter("users", "cn=a1,o=sys", Protected("one")),
                Filter("groups", "CN=a1, o=sys", Protected("one")),
                Filter("other", "cn=a1,o=sys", Protected("two")),
                Filter("loopback", "cn=a1,o=sys")));

            Assert.StartsWith("Beryllium:Filters:2:Account (filter \"other\")", conflict);
            Assert.Contains("differs from the one of filter \"users\"", conflict);
            Assert.DoesNotContain("two", conflict.Replace("filters", "", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(0, 60, 300, 30, 300, "MaxConnectionsPerAccount 0")]
        [InlineData(33, 60, 300, 30, 300, "MaxConnectionsPerAccount 33")]
        [InlineData(8, -1, 300, 30, 300, "ValidateAfterSeconds -1")]
        [InlineData(8, 60, 0, 30, 300, "IdleTimeoutSeconds 0")]
        [InlineData(8, 60, 300, 0, 300, "OperationTimeoutSeconds 0")]
        [InlineData(8, 60, 300, 3601, 300, "OperationTimeoutSeconds 3601")]
        [InlineData(8, 60, 300, 30, -1, "BindPauseSeconds -1")]
        public void Pool_settings_out_of_range_are_rejected(int maxConnections, int validateAfter, int idleTimeout, int operationTimeout,
            int bindPause, string problem)
        {
            BerylliumOptions options = new()
            {
                Filters = [Filter("users", "cn=a1,o=sys")],
                Rest = { Seed = Seed },
                Pool =
                {
                    MaxConnectionsPerAccount = maxConnections,
                    ValidateAfterSeconds = validateAfter,
                    IdleTimeoutSeconds = idleTimeout,
                    OperationTimeoutSeconds = operationTimeout,
                    BindPauseSeconds = bindPause,
                },
            };

            string failure = Assert.Single(new SettingsValidator().Validate(null, options).Failures!);
            Assert.StartsWith("Beryllium:Pool: " + problem, failure);
        }

        [Fact]
        public void The_account_binds_from_configuration_as_an_object()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Filters:0:Name"] = "users",
                ["Beryllium:Filters:0:Account:User"] = "cn=a1,o=sys",
                ["Beryllium:Filters:0:Account:Password"] = "cms:x",
                ["Beryllium:Pool:IdleTimeoutSeconds"] = "120",
            }).Build();
            BerylliumOptions options = new();
            configuration.GetSection(BerylliumOptions.SectionName).Bind(options);

            MonitoredSearch filter = Assert.Single(options.Filters);
            Assert.Equal("cn=a1,o=sys", filter.ServiceAccountDn);
            Assert.True(filter.CanWriteBack);
            Assert.Equal(120, options.Pool.IdleTimeoutSeconds);
            Assert.Equal(8, options.Pool.MaxConnectionsPerAccount);
            Assert.True(new AccountFormValidator(configuration).Validate(null, options).Succeeded);
        }

        [Fact]
        public void An_account_still_given_as_a_DN_string_stops_startup()
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Filters:0:Name"] = "users",
                ["Beryllium:Filters:0:Account"] = "cn=a1,o=sys",
                ["Beryllium:Filters:1:Name"] = "groups",
            }).Build();
            BerylliumOptions options = new();
            configuration.GetSection(BerylliumOptions.SectionName).Bind(options);

            Assert.Null(options.Filters[0].ServiceAccountDn); // bound as an object, the string would be lost
            ValidateOptionsResult result = new AccountFormValidator(configuration).Validate(null, options);
            string failure = Assert.Single(result.Failures!);
            Assert.StartsWith("Beryllium:Filters:0:Account (filter \"users\") is a DN string", failure);
            Assert.Contains("\"Account\": { \"User\": \"cn=a1,o=sys\" }", failure);
        }
    }
}