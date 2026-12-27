using System.Security.Cryptography.X509Certificates;

using Beryllium.Drivers;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests
{
    public sealed class RestSettingsTests
    {
        private const string Thumbprint = "0123456789ABCDEF0123456789abcdef01234567";

        private static RestSettings Read(params (string Name, string? Value)[] settings)
        {
            return RestSettings.Read(new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(static s => KeyValuePair.Create($"Drivers:0:Rest:{s.Name}", s.Value)))
                .Build().GetSection("Drivers:0"));
        }

        [Theory]
        [InlineData("https://idm.example", "https://idm.example/")]
        [InlineData("https://idm.example/api", "https://idm.example/api/")]
        [InlineData("https://idm.example:8443/api/", "https://idm.example:8443/api/")]
        [InlineData("http://idm.example/api", "http://idm.example/api/")]
        public void The_url_of_a_call_is_added_to_the_address(string target, string expected)
        {
            RestSettings settings = Read(("Target", target), ("ClientCertificateThumbprint", ""), ("TrustedCertificateThumbprint", " "));

            Assert.Equal(new Uri(expected), settings.Target);
            Assert.Null(settings.ClientCertificate);
            Assert.Null(settings.TrustedCertificateThumbprint);
        }

        [Fact]
        public void A_thumbprint_copied_from_the_certificate_dialog_is_accepted()
        {
            RestSettings settings = Read(("Target", "https://idm.example"), ("TrustedCertificateThumbprint", "\u200e01 23 45 67 89 AB CD EF 01:23:45:67:89:ab:cd:ef-01-23-45-67"));

            Assert.Equal(Thumbprint, settings.TrustedCertificateThumbprint);
        }

        [Theory]
        [InlineData("Target", null)]
        [InlineData("Target", "idm.example")]
        [InlineData("Target", "/api")]
        [InlineData("Target", "ldaps://bob:Secret@idm.example")]
        [InlineData("Target", "https://bob:Secret@idm.example/api")] // .NET sends none of these with a call
        [InlineData("Target", "https://idm.example/api?key=Secret")]
        [InlineData("Target", "https://idm.example/api#Secret")]
        [InlineData("TrustedCertificateThumbprint", "12 34")]
        [InlineData("ClientCertificateThumbprint", "12 34")]
        [InlineData("ClientCertificateThumbprint", Thumbprint)] // not installed
        [InlineData("ClientCertificateThumprint", Thumbprint)] // misspelt
        public void A_wrong_setting_is_named(string name, string? value)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                name == "Target" ? Read((name, value)) : Read(("Target", "https://idm.example"), (name, value)));

            Assert.Contains($"Drivers:0:Rest:{name}", ex.Message);
            Assert.DoesNotContain("Secret", ex.ToString());
        }

        [Theory]
        [InlineData("ClientCertificateThumbprint")]
        [InlineData("TrustedCertificateThumbprint")]
        public void Certificates_need_https(string name)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => Read(("Target", "http://idm.example"), (name, Thumbprint)));

            Assert.Contains("https://", ex.Message);
        }

        [Fact]
        public void A_client_certificate_of_the_handlers_own_needs_its_private_key()
        {
            using X509Certificate2 certificate = TestCertificates.Create("no key");
            using X509Certificate2 publicOnly = TestCertificates.PublicOnly(certificate);

            _ = Assert.Throws<ArgumentException>(() => new RestSettings(new Uri("https://idm.example"), publicOnly));
        }

        [Fact]
        public void The_copy_with_the_private_key_is_taken_from_whichever_store_has_it()
        {
            using X509Certificate2 certificate = TestCertificates.Create("client");
            X509Certificate2 other = TestCertificates.Create("other");

            using X509Certificate2 found = CertificateStores.FindWithKey(certificate.Thumbprint.ToLowerInvariant(),
                [[other, TestCertificates.PublicOnly(certificate)], [new X509Certificate2(certificate)]]);

            Assert.Equal(certificate.Thumbprint, found.Thumbprint);
            Assert.True(found.HasPrivateKey);
            Assert.Equal(IntPtr.Zero, other.Handle);
        }

        [Fact]
        public void A_certificate_installed_without_its_private_key_is_told_apart_from_a_missing_one()
        {
            using X509Certificate2 certificate = TestCertificates.Create("client");

            InvalidOperationException withoutKey = Assert.Throws<InvalidOperationException>(() =>
                CertificateStores.FindWithKey(certificate.Thumbprint, [[TestCertificates.PublicOnly(certificate)], []]));
            InvalidOperationException missing = Assert.Throws<InvalidOperationException>(() => CertificateStores.FindWithKey(certificate.Thumbprint, [[], []]));

            Assert.Contains("private key", withoutKey.Message);
            Assert.Contains("CN=client", withoutKey.Message);
            Assert.Contains("no certificate", missing.Message);
        }
    }
}