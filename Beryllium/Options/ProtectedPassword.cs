using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;

namespace Beryllium.Options
{
    /// <summary>
    /// Encrypts passwords for the settings with a certificate: the value is a CMS envelope (RFC 5652; AES-256 content,
    /// RSA-OAEP-SHA256 key transport) for one or more certificates, so anyone with the public certificate can make a value,
    /// but only accounts allowed to use a matching private key can read it. Give the service account read access to the
    /// private key and nobody else (besides SYSTEM and administrators). The certificate is looked up in
    /// <c>LocalMachine\My</c>, then <c>CurrentUser\My</c>, and a copy with its private key is preferred; its expiry is not
    /// checked when decrypting.
    /// </summary>
    public static class ProtectedPassword
    {
        /// <summary>Marks a value made by <c>Beryllium.exe --protect</c>.</summary>
        public const string Prefix = "cms:";

        private static readonly StoreLocation[] StoreLocations = [StoreLocation.LocalMachine, StoreLocation.CurrentUser];

        // Certificates the tests add, searched besides the stores.
        private static readonly List<X509Certificate2> ExtraCertificates = [];

        /// <summary>The value to put in Credentials:Password, decryptable with any of <paramref name="certificates"/>.</summary>
        /// <exception cref="InvalidOperationException">No certificate, or one that cannot encrypt (expired, not RSA).</exception>
        public static string Protect(string password, IReadOnlyCollection<X509Certificate2> certificates)
        {
            if (certificates.Count == 0)
            {
                throw new InvalidOperationException("No certificate to encrypt the password for.");
            }

            CmsRecipientCollection recipients = [];
            foreach (X509Certificate2 certificate in certificates)
            {
                if (certificate.NotAfter < DateTime.Now)
                {
                    throw new InvalidOperationException($"Certificate {Describe(certificate)} expired on {certificate.NotAfter:yyyy-MM-dd}.");
                }

                using (RSA? key = certificate.GetRSAPublicKey())
                {
                    if (key is null)
                    {
                        throw new InvalidOperationException($"Certificate {Describe(certificate)} has no RSA key.");
                    }
                }

                _ = recipients.Add(new CmsRecipient(SubjectIdentifierType.IssuerAndSerialNumber, certificate, RSAEncryptionPadding.OaepSHA256));
            }

            EnvelopedCms envelope = new(
                new ContentInfo(Encoding.UTF8.GetBytes(password)), new AlgorithmIdentifier(new Oid("2.16.840.1.101.3.4.1.42"))); // AES-256-CBC
            envelope.Encrypt(recipients);
            return Prefix + Convert.ToBase64String(envelope.Encode());
        }

        /// <summary>The password from a Credentials:Password value.</summary>
        /// <exception cref="InvalidOperationException">The value is not one this account can decrypt; the message says why.</exception>
        public static string Unprotect(string value) => Unprotect(value, FindCertificate);

        /// <summary>
        /// The password from <paramref name="value"/>, decrypted with the first of <paramref name="certificates"/> that it
        /// was made for (tests use this to choose the certificates).
        /// </summary>
        internal static string Unprotect(string value, IEnumerable<X509Certificate2> certificates) =>
            Unprotect(value, id => certificates.FirstOrDefault(c => Matches(c, id)) is { } found ? new X509Certificate2(found) : null);

        /// <summary>Why this account cannot decrypt <paramref name="value"/>, or null when it can.</summary>
        public static string? Problem(string value)
        {
            try { _ = Unprotect(value); return null; }
            catch (InvalidOperationException ex) { return ex.Message; }
        }

        /// <summary>Makes <paramref name="certificate"/> (with its private key) usable for decrypting; for tests.</summary>
        internal static void AddCertificateForTests(X509Certificate2 certificate)
        {
            lock (ExtraCertificates)
            {
                ExtraCertificates.Add(certificate);
            }
        }

        /// <summary>
        /// The certificate for <c>--protect</c>: a .cer (or other certificate) file, or a thumbprint in
        /// <c>LocalMachine\My</c> or <c>CurrentUser\My</c>. Only the public part is used.
        /// </summary>
        /// <exception cref="InvalidOperationException">No such file or certificate, or a file that cannot be read as one.</exception>
        public static X509Certificate2 LoadCertificate(string fileOrThumbprint)
        {
            if (File.Exists(fileOrThumbprint))
            {
                try
                {
                    return X509CertificateLoader.LoadCertificateFromFile(fileOrThumbprint);
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"\"{fileOrThumbprint}\" cannot be read as a certificate (a .cer file, without a private key): {ex.Message}", ex);
                }
            }

            if (NormalizeThumbprint(fileOrThumbprint) is not { } thumbprint)
            {
                throw new InvalidOperationException($"\"{fileOrThumbprint}\" is neither a certificate file nor a certificate thumbprint (40 hex digits).");
            }

            foreach (X509Certificate2Collection certificates in InstalledCertificates())
            {
                X509Certificate2? found = certificates.FirstOrDefault(c => string.Equals(c.Thumbprint, thumbprint, StringComparison.OrdinalIgnoreCase));
                DisposeAllBut(certificates, found);
                if (found is not null)
                {
                    return found;
                }
            }
            throw new InvalidOperationException($"No certificate with thumbprint {thumbprint} in LocalMachine\\My or CurrentUser\\My.");
        }

        /// <summary>
        /// The 40 hex digits of a SHA-1 certificate thumbprint, or null when <paramref name="thumbprint"/> is not one.
        /// Those copied from the certificate dialog often carry spaces and an invisible left-to-right mark; other tools
        /// put ':' or '-' between the bytes.
        /// </summary>
        internal static string? NormalizeThumbprint(string thumbprint)
        {
            string digits = new([.. thumbprint.Where(static c => !char.IsWhiteSpace(c) && c is not (':' or '-')
                && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)]);
            return digits.Length == 40 && digits.All(char.IsAsciiHexDigit) ? digits : null;
        }

        private static void DisposeAllBut(X509Certificate2Collection certificates, X509Certificate2? kept)
        {
            foreach (X509Certificate2 certificate in certificates)
            {
                if (!ReferenceEquals(certificate, kept))
                {
                    certificate.Dispose();
                }
            }
        }

        /// <param name="find">Gives the installed certificate of a recipient; it is disposed here.</param>
        private static string Unprotect(string value, Func<X509IssuerSerial, X509Certificate2?> find)
        {
            value = value.Trim();
            if (!value.StartsWith(Prefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    "it is not a value made by Beryllium.exe --protect (it may be the password itself, or a value from an older version). " +
                    "Run Beryllium.exe --protect and use its output.");
            }

            EnvelopedCms envelope = new();
            try
            {
                envelope.Decode(Convert.FromBase64String(value[Prefix.Length..]));
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                throw new InvalidOperationException("the value is damaged (not a complete Beryllium.exe --protect output). Run --protect again.", ex);
            }

            // Any one of the certificates is enough: one that is here but cannot be used (its key was not imported, or the
            // account has no access to it) must not stop the next from being tried, as while certificates are replaced.
            List<string> wanted = [];
            InvalidOperationException? unusable = null;
            foreach (RecipientInfo recipient in envelope.RecipientInfos)
            {
                if (recipient.RecipientIdentifier.Value is not X509IssuerSerial id)
                {
                    continue;
                }

                using X509Certificate2? certificate = find(id);
                if (certificate is null)
                {
                    wanted.Add($"serial number {id.SerialNumber} issued by {id.IssuerName}");
                    continue;
                }

                RSA? key;
                try { key = certificate.GetRSAPrivateKey(); }
                catch (CryptographicException) { key = null; } // "Keyset does not exist": no access to the key
                if (key is null)
                {
                    unusable ??= new InvalidOperationException(
                        $"the account {Account()} cannot use the private key of certificate {Describe(certificate)}. " +
                        "Grant it read access in certlm.msc (the certificate's All Tasks, Manage Private Keys).");
                    continue;
                }

                using (key)
                {
                    try
                    {
                        envelope.Decrypt(recipient, key);
                    }
                    catch (CryptographicException ex)
                    {
                        unusable ??= new InvalidOperationException($"decrypting with certificate {Describe(certificate)} failed: {ex.Message}", ex);
                        continue;
                    }
                }
                return Encoding.UTF8.GetString(envelope.ContentInfo.Content);
            }
            throw unusable ?? new InvalidOperationException(
                $"it was made for a certificate that is not installed here ({string.Join("; ", wanted)}). " +
                "Install that certificate with its private key in LocalMachine\\My, or run Beryllium.exe --protect for this server's certificate.");
        }

        /// <summary>The installed certificate <paramref name="id"/> names, for the caller to dispose; null when there is none.</summary>
        private static X509Certificate2? FindCertificate(X509IssuerSerial id)
        {
            lock (ExtraCertificates)
            {
                if (ExtraCertificates.FirstOrDefault(c => Matches(c, id)) is { } extra)
                {
                    return new X509Certificate2(extra);
                }
            }

            return FindCertificate(id, InstalledCertificates());
        }

        /// <summary>
        /// The certificate <paramref name="id"/> names in the first of <paramref name="stores"/> that has it with its private
        /// key; one without the key only when no store has better, so that it is named in the error. All others are disposed.
        /// </summary>
        internal static X509Certificate2? FindCertificate(X509IssuerSerial id, IEnumerable<X509Certificate2Collection> stores)
        {
            X509Certificate2? withoutKey = null;
            foreach (X509Certificate2Collection certificates in stores)
            {
                List<X509Certificate2> matches = [.. certificates.Where(c => Matches(c, id))];
                if (matches.FirstOrDefault(static c => c.HasPrivateKey) is { } withKey)
                {
                    DisposeAllBut(certificates, withKey);
                    withoutKey?.Dispose();
                    return withKey;
                }
                withoutKey ??= matches.FirstOrDefault();
                DisposeAllBut(certificates, withoutKey);
            }
            return withoutKey;
        }

        /// <summary>The certificates of each store there is, for the caller to dispose; an account that never had one may lack its own.</summary>
        private static IEnumerable<X509Certificate2Collection> InstalledCertificates()
        {
            foreach (StoreLocation location in StoreLocations)
            {
                using X509Store store = new(StoreName.My, location);
                try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
                catch (CryptographicException) { continue; }
                yield return store.Certificates;
            }
        }

        private static bool Matches(X509Certificate2 certificate, X509IssuerSerial id) =>
            string.Equals(certificate.SerialNumber, id.SerialNumber, StringComparison.OrdinalIgnoreCase)
            && string.Equals(certificate.Issuer, id.IssuerName, StringComparison.OrdinalIgnoreCase);

        internal static string Describe(X509Certificate2 certificate) => $"\"{certificate.Subject}\" ({certificate.Thumbprint})";

        private static string Account() => System.Security.Principal.WindowsIdentity.GetCurrent().Name;
    }
}