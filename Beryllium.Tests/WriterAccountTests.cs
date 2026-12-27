using Beryllium.Options;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests
{
    public sealed class WriterAccountTests
    {
        private static DriverOptions Filter(string name) => new()
        {
            Name = name,
            Filter = { BaseDn = "o=org" },
            HandlerAssembly = TestPlugin.Assembly,
            HandlerClass = TestPlugin.Class,
        };

        private static string Protected(string password) => ProtectedPassword.Protect(password, [TestCertificates.Default]);

        private static BerylliumOptions Options(string? user, string? password = null) => new()
        {
            Host = "ldap.test",
            WriterAccount = user is null && password is null ? null : new Credentials { User = user, Password = password },
            Drivers = [Filter("users")],
        };

        private static List<string> Problems(BerylliumOptions options) =>
            new SettingsValidator().Validate(null, options).Failures?.ToList() ?? [];

        private static IConfiguration Configuration(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();

        [Fact]
        public void Without_a_writer_account_nothing_is_written_or_skipped()
        {
            BerylliumOptions options = Options(user: null);

            Assert.Empty(Problems(options));
            Assert.Null(options.WriterDn);
            Assert.False(options.CanWriteBack);
        }

        [Fact]
        public void A_writer_account_without_a_password_is_for_loopback_only()
        {
            BerylliumOptions options = Options(" cn=a1,o=sys ");

            Assert.Empty(Problems(options));
            Assert.Equal("cn=a1,o=sys", options.WriterDn);
            Assert.False(options.CanWriteBack);
        }

        [Fact]
        public void A_writer_account_with_a_password_can_write_back()
        {
            BerylliumOptions options = Options("cn=a1,o=sys", Protected("pw"));

            Assert.Empty(Problems(options));
            Assert.True(options.CanWriteBack);
        }

        [Fact]
        public void A_writer_account_that_is_not_a_DN_has_no_user_or_does_not_decrypt_is_rejected()
        {
            Assert.Contains(Problems(Options("a1.sys")),
                static p => p.StartsWith("Beryllium:WriterAccount (writer account): User \"a1.sys\" is not an LDAP DN", StringComparison.Ordinal));
            Assert.Contains(Problems(Options(null, Protected("pw"))),
                static p => p.StartsWith("Beryllium:WriterAccount (writer account) has a Password but no User", StringComparison.Ordinal));
            Assert.Contains(Problems(Options("cn=a1,o=sys", "plain")),
                static p => p.Contains("Password cannot be decrypted", StringComparison.Ordinal));
        }

        [Theory]
        [InlineData(0, 60, 300, 30, 300, "MaxConnections 0")]
        [InlineData(65, 60, 300, 30, 300, "MaxConnections 65")]
        [InlineData(8, -1, 300, 30, 300, "ValidateAfterSeconds -1")]
        [InlineData(8, 60, 0, 30, 300, "IdleTimeoutSeconds 0")]
        [InlineData(8, 60, 300, 0, 300, "OperationTimeoutSeconds 0")]
        [InlineData(8, 60, 300, 3601, 300, "OperationTimeoutSeconds 3601")]
        [InlineData(8, 60, 300, 30, -1, "BindPauseSeconds -1")]
        public void Pool_settings_out_of_range_are_rejected(int maxConnections, int validateAfter, int idleTimeout, int operationTimeout,
            int bindPause, string problem)
        {
            BerylliumOptions options = Options("cn=a1,o=sys");
            options.Pool.MaxConnections = maxConnections;
            options.Pool.ValidateAfterSeconds = validateAfter;
            options.Pool.IdleTimeoutSeconds = idleTimeout;
            options.Pool.OperationTimeoutSeconds = operationTimeout;
            options.Pool.BindPauseSeconds = bindPause;

            string failure = Assert.Single(Problems(options));
            Assert.StartsWith("Beryllium:Pool: " + problem, failure);
        }

        [Fact]
        public void Every_setting_of_a_section_that_is_out_of_range_is_reported_at_once()
        {
            BerylliumOptions options = Options("cn=a1,o=sys");
            options.Handlers.MaxRetryDelaySeconds = 0;
            options.Metrics.OtlpEndpoint = "nowhere";
            options.Metrics.OtlpProtocol = "http";
            options.Metrics.ExportIntervalSeconds = 0;
            options.Pool.MaxConnections = 0;
            options.Pool.BindPauseSeconds = -1;

            string[] sections = [.. Problems(options).Select(static p => string.Join(' ', p.Split(' ').Take(2)))];

            Assert.Equal(["Beryllium:Handlers: MaxRetryDelaySeconds", "Beryllium:Metrics: OtlpEndpoint",
                "Beryllium:Metrics: OtlpProtocol", "Beryllium:Metrics: ExportIntervalSeconds", "Beryllium:Pool: MaxConnections",
                "Beryllium:Pool: BindPauseSeconds"], sections);
        }

        [Theory]
        [InlineData(" cn=a1,o=sys\t", "cn=a1,o=sys")]
        [InlineData(@"cn=a1,o=sys\ ", @"cn=a1,o=sys\ ")] // the escaped space is part of the name
        [InlineData(@" cn=a1,o=sys\   ", @"cn=a1,o=sys\ ")]
        [InlineData(@"cn=a1,o=sys\\ ", @"cn=a1,o=sys\\")] // an escaped backslash, then a space that is not
        [InlineData("  ", null)]
        public void The_DN_to_bind_with_has_no_whitespace_around_it(string user, string? dn)
        {
            Assert.Equal(dn, new Credentials { User = user }.Dn);
        }

        [Fact]
        public void The_writer_account_binds_from_configuration()
        {
            IConfiguration configuration = Configuration(new()
            {
                ["Beryllium:WriterAccount:User"] = "cn=a1,o=sys",
                ["Beryllium:WriterAccount:Password"] = "cms:x",
                ["Beryllium:Drivers:0:Name"] = "users",
                ["Beryllium:Pool:IdleTimeoutSeconds"] = "120",
            });
            BerylliumOptions options = new();
            configuration.GetSection(BerylliumOptions.SectionName).Bind(options);

            Assert.Equal("cn=a1,o=sys", options.WriterDn);
            Assert.True(options.CanWriteBack);
            Assert.Equal(120, options.Pool.IdleTimeoutSeconds);
            Assert.Equal(8, options.Pool.MaxConnections);
        }
    }
}