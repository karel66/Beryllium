using System.Security.Cryptography.X509Certificates;

using Beryllium.Commands;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests
{
    public sealed class ProtectedPasswordTests : IDisposable
    {
        private const string Password = "pä$$ wörd";
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "beryllium-cert-" + Guid.NewGuid().ToString("N"));

        public ProtectedPasswordTests() => Directory.CreateDirectory(this._folder);

        public void Dispose() => Directory.Delete(this._folder, recursive: true);

        [Fact]
        public void A_value_decrypts_with_any_certificate_it_was_made_for()
        {
            X509Certificate2 a = TestCertificates.Create("a");
            X509Certificate2 b = TestCertificates.Create("b");
            string value = ProtectedPassword.Protect(Password, [a, b]);

            Assert.StartsWith(ProtectedPassword.Prefix, value);
            Assert.Equal(Password, ProtectedPassword.Unprotect(value, [a]));
            Assert.Equal(Password, ProtectedPassword.Unprotect(value, [b]));
        }

        [Fact]
        public void Only_the_public_certificate_is_needed_to_encrypt()
        {
            X509Certificate2 certificate = TestCertificates.Create("public");
            string value = ProtectedPassword.Protect(Password, [TestCertificates.PublicOnly(certificate)]);
            Assert.Equal(Password, ProtectedPassword.Unprotect(value, [certificate]));
        }

        [Fact]
        public void A_value_for_a_certificate_that_is_not_here_says_which_one_it_needs()
        {
            X509Certificate2 other = TestCertificates.Create("other");
            string value = ProtectedPassword.Protect(Password, [other]);

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => ProtectedPassword.Unprotect(value, [TestCertificates.Create("mine")]));
            Assert.Contains("not installed", ex.Message);
            Assert.Contains(other.SerialNumber, ex.Message);
            Assert.Contains("CN=other", ex.Message);
        }

        [Fact]
        public void A_certificate_without_a_usable_private_key_is_reported_with_the_account()
        {
            X509Certificate2 certificate = TestCertificates.Create("no key");
            string value = ProtectedPassword.Protect(Password, [certificate]);

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() =>
                ProtectedPassword.Unprotect(value, [TestCertificates.PublicOnly(certificate)]));
            Assert.Contains("cannot use the private key", ex.Message);
            Assert.Contains(certificate.Thumbprint, ex.Message);
            Assert.Contains(Environment.UserName, ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("secret", "not a value made by Beryllium.exe --protect")]                 // the password itself
        [InlineData("AQAAANCMnd8BFdERjHoAwE/Cl+sBAAAA", "not a value made by Beryllium.exe --protect")] // an old DPAPI value
        [InlineData("cms:bm90IGNtcw==", "damaged")]
        [InlineData("cms:not base64!", "damaged")]
        public void A_value_that_is_not_a_protect_output_is_rejected(string value, string reason)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => ProtectedPassword.Unprotect(value));
            Assert.Contains(reason, ex.Message);
            Assert.Equal(ex.Message, ProtectedPassword.Problem(value));
        }

        [Fact]
        public void A_damaged_value_is_rejected()
        {
            string value = ProtectedPassword.Protect(Password, [TestCertificates.Default]);
            Assert.Contains("damaged", ProtectedPassword.Problem(value[..^20]));
            Assert.Null(ProtectedPassword.Problem(value));
        }

        [Fact]
        public void An_expired_certificate_is_not_used_for_new_values()
        {
            X509Certificate2 expired = TestCertificates.Create("expired", notAfter: DateTimeOffset.Now.AddDays(-1));
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => ProtectedPassword.Protect(Password, [expired]));
            Assert.Contains("expired", ex.Message);
        }

        [Theory]
        [InlineData("not-a-thumbprint", "neither a certificate file nor a certificate thumbprint")]
        [InlineData("\u200E00 11 22 33 44 55 66 77 88 99 aa bb cc dd ee ff 00 11 22 33", "No certificate with thumbprint 00112233445566778899aabbccddeeff00112233")]
        public void An_unknown_certificate_name_is_reported(string name, string message)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => ProtectedPassword.LoadCertificate(name));
            Assert.Contains(message, ex.Message);
        }

        [Fact]
        public void The_protect_command_encrypts_for_a_certificate_file()
        {
            X509Certificate2 certificate = TestCertificates.Create("file");
            string cer = Path.Combine(this._folder, "beryllium.cer");
            File.WriteAllBytes(cer, certificate.Export(X509ContentType.Cert));
            StringWriter output = new();

            int exit = ProtectCommand.Run([ProtectCommand.CertificateOption, cer], new StringReader("s3cr3t\n"), output, new StringWriter(),
                interactive: false);

            Assert.Equal(0, exit);
            Assert.Equal("s3cr3t", ProtectedPassword.Unprotect(output.ToString().Trim(), [certificate]));
        }

        [Fact]
        public void A_byte_order_mark_from_piped_input_is_not_part_of_the_password()
        {
            StringWriter output = new();
            Assert.Equal(0, ProtectCommand.Encrypt(new StringReader("\uFEFFs3cr3t\r\n"), output, new StringWriter(), interactive: false,
                [TestCertificates.Default]));
            Assert.Equal("s3cr3t", ProtectedPassword.Unprotect(output.ToString().Trim()));
        }

        [Fact]
        public void The_protect_command_takes_the_certificates_from_the_settings()
        {
            X509Certificate2 certificate = TestCertificates.Create("settings");
            string cer = Path.Combine(this._folder, "settings.cer");
            File.WriteAllBytes(cer, certificate.Export(X509ContentType.Cert));
            IConfigurationRoot settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Beryllium:Encryption:Certificates:0"] = cer,
            }).Build();
            StringWriter output = new();

            Assert.Equal(0, ProtectCommand.Run([], new StringReader("s3cr3t\n"), output, new StringWriter(), interactive: false, settings));
            Assert.Equal("s3cr3t", ProtectedPassword.Unprotect(output.ToString().Trim(), [certificate]));
        }

        [Fact]
        public void The_protect_command_needs_a_certificate_and_known_arguments()
        {
            StringWriter error = new();
            IConfigurationRoot empty = new ConfigurationBuilder().Build();

            Assert.Equal(2, ProtectCommand.Run([], new StringReader("s3cr3t\n"), new StringWriter(), error, interactive: false, empty));
            Assert.Contains("Beryllium:Encryption:Certificates", error.ToString());

            Assert.Equal(2, ProtectCommand.Run(["--other"], new StringReader("s3cr3t\n"), new StringWriter(), error, interactive: false, empty));
            Assert.Contains("Unknown argument \"--other\"", error.ToString());
        }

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

            int exit = ProtectCommand.Encrypt(new StringReader("s3cr3t\n"), output, error, interactive: false, [TestCertificates.Default]);

            Assert.Equal(0, exit);
            string value = output.ToString().Trim();
            Assert.DoesNotContain("s3cr3t", value);
            Assert.Equal("s3cr3t", ProtectedPassword.Unprotect(value));
            Assert.Equal(1, ProtectCommand.Encrypt(new StringReader(""), new StringWriter(), error, interactive: false, [TestCertificates.Default]));
        }

        [Fact]
        public void A_certificate_that_cannot_be_used_does_not_stop_the_next_one_from_being_tried()
        {
            // While certificates are replaced: the first is here without its key, the second is usable.
            X509Certificate2 old = TestCertificates.Create("old");
            X509Certificate2 current = TestCertificates.Create("new");
            string value = ProtectedPassword.Protect(Password, [old, current]);
            string reversed = ProtectedPassword.Protect(Password, [current, old]);

            Assert.Equal(Password, ProtectedPassword.Unprotect(value, [TestCertificates.PublicOnly(old), current]));
            Assert.Equal(Password, ProtectedPassword.Unprotect(reversed, [TestCertificates.PublicOnly(old), current]));

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => ProtectedPassword.Unprotect(value, [TestCertificates.PublicOnly(old)]));
            Assert.Contains("cannot use the private key", ex.Message);
        }
    }
}