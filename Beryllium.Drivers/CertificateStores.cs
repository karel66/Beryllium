using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Beryllium.Drivers
{
    /// <summary>
    /// Finds a client certificate in the Windows stores. The service has the like for its own certificates
    /// (<c>ProtectedPassword</c>), but a handler cannot use the service's classes.
    /// </summary>
    internal static class CertificateStores
    {
        /// <summary>The certificate, whose private key this account can use, from LocalMachine\My or else CurrentUser\My. The caller disposes it.</summary>
        /// <exception cref="InvalidOperationException">There is none, or its private key is missing or not for this account.</exception>
        public static X509Certificate2 FindWithKey(string thumbprint)
        {
            return FindWithKey(thumbprint, Installed());
        }

        /// <summary>Looks in <paramref name="stores"/> in turn, and disposes every certificate it does not return.</summary>
        internal static X509Certificate2 FindWithKey(string thumbprint, IEnumerable<X509Certificate2Collection> stores)
        {
            string problem = $"there is no certificate {thumbprint} in LocalMachine\\My or CurrentUser\\My.";
            foreach (X509Certificate2Collection certificates in stores)
            {
                X509Certificate2? found = certificates.FirstOrDefault(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase));
                foreach (X509Certificate2 other in certificates.Where(c => !ReferenceEquals(c, found)))
                {
                    other.Dispose();
                }

                if (found is null)
                {
                    continue;
                }
                if (KeyProblem(found) is not { } keyProblem)
                {
                    return found;
                }
                problem = keyProblem; // the other store may have a copy that works
                found.Dispose();
            }
            throw new InvalidOperationException(problem);
        }

        /// <summary>
        /// The 40 hex digits of a SHA-1 thumbprint, or null when it is not one. Copied from the certificate dialog it may have
        /// spaces and an invisible mark in it, and other tools put ':' or '-' between the bytes.
        /// </summary>
        public static string? NormalizeThumbprint(string thumbprint)
        {
            string digits = new([.. thumbprint.Where(static c => !char.IsWhiteSpace(c) && c is not (':' or '-')
                && char.GetUnicodeCategory(c) != UnicodeCategory.Format)]);
            return digits.Length == 40 && digits.All(char.IsAsciiHexDigit) ? digits : null;
        }

        /// <summary>Why the private key cannot be used, or null. Windows says that a key exists also to accounts that may not use it, so it is opened.</summary>
        private static string? KeyProblem(X509Certificate2 certificate)
        {
            string name = $"certificate \"{certificate.Subject}\" ({certificate.Thumbprint})";
            if (!certificate.HasPrivateKey)
            {
                return $"{name} is installed without its private key.";
            }
            try
            {
                using AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey();
                return key is null ? $"{name} has neither an RSA nor an ECDSA key." : null;
            }
            catch (CryptographicException ex)
            {
                return $"the account {Environment.UserDomainName}\\{Environment.UserName} cannot use the private key of {name}: {ex.Message} " +
                    "Grant it read access in certlm.msc (the certificate's All Tasks, Manage Private Keys).";
            }
        }

        private static IEnumerable<X509Certificate2Collection> Installed()
        {
            foreach (StoreLocation location in new[] { StoreLocation.LocalMachine, StoreLocation.CurrentUser })
            {
                using X509Store store = new(StoreName.My, location);
                try
                {
                    store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                }
                catch (CryptographicException)
                {
                    continue; // an account that never had a certificate may have no store
                }
                yield return store.Certificates;
            }
        }
    }
}