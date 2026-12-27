using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Beryllium.Options;

namespace Beryllium.Tests
{
    /// <summary>Self-signed certificates with in-memory keys, so the tests never touch a certificate store.</summary>
    internal static class TestCertificates
    {
        /// <summary>A certificate that <see cref="ProtectedPassword.Unprotect(string)"/> can use, as if installed.</summary>
        public static readonly X509Certificate2 Default = Registered(Create("Beryllium test"));

        public static X509Certificate2 Create(string name, DateTimeOffset? notAfter = null)
        {
            using RSA key = RSA.Create(2048); // the certificate gets a copy
            CertificateRequest request = new($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return request.CreateSelfSigned(DateTimeOffset.Now.AddYears(-2), notAfter ?? DateTimeOffset.Now.AddYears(1));
        }

        /// <summary>
        /// A certificate a TLS connection can use: Windows takes no in-memory key for one, so this has a key file, which is
        /// deleted when the certificate is disposed. Still in no certificate store.
        /// </summary>
        public static X509Certificate2 CreateForTls(string name)
        {
            using X509Certificate2 certificate = Create(name);
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
        }

        /// <summary>The same certificate without its private key, like an exported .cer.</summary>
        public static X509Certificate2 PublicOnly(X509Certificate2 certificate) =>
            X509CertificateLoader.LoadCertificate(certificate.Export(X509ContentType.Cert));

        private static X509Certificate2 Registered(X509Certificate2 certificate)
        {
            ProtectedPassword.AddCertificateForTests(certificate);
            return certificate;
        }
    }
}