using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;

namespace Beryllium.Options
{
    /// <summary>
    /// An account to bind with (config: <c>"Credentials": { "User": "&lt;dn&gt;", "Password": "&lt;protected password&gt;" }</c>).
    /// <see cref="Password"/> is never the password itself but its form encrypted for a certificate, made with
    /// <c>Beryllium.exe --protect</c> (see <see cref="ProtectedPassword"/>).
    /// </summary>
    public sealed class Credentials
    {
        /// <summary>The account's full LDAP DN.</summary>
        public string? User { get; set; }

        /// <summary>The password, encrypted for a certificate by <c>Beryllium.exe --protect</c> (<c>cms:</c> + base64).</summary>
        public string? Password { get; set; }

        /// <summary>The DN to bind with, or null when no user is set.</summary>
        public string? Dn => string.IsNullOrWhiteSpace(this.User) ? null : this.User;

        /// <summary>
        /// Configuration errors: a user without a password (unless <paramref name="passwordRequired"/> is false) or a
        /// password without a user, a user that is not an LDAP DN, or a password that this account cannot decrypt.
        /// <paramref name="path"/> is the config path of this section.
        /// </summary>
        public IEnumerable<string> Problems(string path, string? describedAs = null, bool passwordRequired = true)
        {
            string at = describedAs is null ? path : $"{path} ({describedAs})";
            bool user = this.Dn is not null, password = !string.IsNullOrWhiteSpace(this.Password);
            if (user && !password && passwordRequired)
            {
                yield return $"{at} has a User but no Password. Run Beryllium.exe --protect and put its output in " +
                             $"{path}:Password (or {path.Replace(":", "__")}__Password).";
            }

            if (password && !user)
            {
                yield return $"{at} has a Password but no User.";
            }

            if (user && !Ldap.DN.LooksLikeLdapDn(this.Dn!))
            {
                yield return $"{at}: User \"{this.Dn}\" is not an LDAP DN (cn=name,ou=unit,o=org).";
            }

            if (password && ProtectedPassword.Problem(this.Password!) is { } why)
            {
                yield return $"{at}: Password cannot be decrypted: {why}";
            }
        }

        /// <summary>Never shows the password.</summary>
        public override string ToString() => this.User ?? "";
    }

    /// <summary>
    /// Encrypts passwords for the settings with a certificate: the value is a CMS envelope (RFC 5652; AES-256 content,
    /// RSA-OAEP-SHA256 key transport) for one or more certificates, so anyone with the public certificate can make a value,
    /// but only accounts allowed to use a matching private key can read it. Give the service account read access to the
    /// private key and nobody else (besides SYSTEM and administrators). The certificate is looked up in
    /// <c>LocalMachine\My</c>, then <c>CurrentUser\My</c>; its expiry is not checked when decrypting.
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

                recipients.Add(new CmsRecipient(SubjectIdentifierType.IssuerAndSerialNumber, certificate, RSAEncryptionPadding.OaepSHA256));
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
            Unprotect(value, id => certificates.FirstOrDefault(c => Matches(c, id)));

        /// <summary>Why this account cannot decrypt <paramref name="value"/>, or null when it can.</summary>
        public static string? Problem(string value)
        {
            try { Unprotect(value); return null; }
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
        /// <exception cref="InvalidOperationException">No such file or certificate.</exception>
        public static X509Certificate2 LoadCertificate(string fileOrThumbprint)
        {
            if (File.Exists(fileOrThumbprint))
            {
                return X509CertificateLoader.LoadCertificateFromFile(fileOrThumbprint);
            }

            // Thumbprints copied from the certificate dialog often carry spaces and an invisible left-to-right mark.
            string thumbprint = new([.. fileOrThumbprint.Where(Uri.IsHexDigit)]);
            if (thumbprint.Length != 40)
            {
                throw new InvalidOperationException($"\"{fileOrThumbprint}\" is neither a certificate file nor a certificate thumbprint (40 hex digits).");
            }

            foreach (StoreLocation location in StoreLocations)
            {
                using X509Store store = new(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false) is [var found, ..])
                {
                    return found;
                }
            }
            throw new InvalidOperationException($"No certificate with thumbprint {thumbprint} in LocalMachine\\My or CurrentUser\\My.");
        }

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

            List<string> wanted = [];
            foreach (RecipientInfo recipient in envelope.RecipientInfos)
            {
                if (recipient.RecipientIdentifier.Value is not X509IssuerSerial id)
                {
                    continue;
                }

                X509Certificate2? certificate = find(id);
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
                    throw new InvalidOperationException(
                        $"the account {Account()} cannot use the private key of certificate {Describe(certificate)}. " +
                        "Grant it read access in certlm.msc (the certificate's All Tasks, Manage Private Keys).");
                }

                using (key)
                {
                    try
                    {
                        envelope.Decrypt(recipient, key);
                    }
                    catch (CryptographicException ex)
                    {
                        throw new InvalidOperationException($"decrypting with certificate {Describe(certificate)} failed: {ex.Message}", ex);
                    }
                }
                return Encoding.UTF8.GetString(envelope.ContentInfo.Content);
            }
            throw new InvalidOperationException(
                $"it was made for a certificate that is not installed here ({string.Join("; ", wanted)}). " +
                "Install that certificate with its private key in LocalMachine\\My, or run Beryllium.exe --protect for this server's certificate.");
        }

        private static X509Certificate2? FindCertificate(X509IssuerSerial id)
        {
            lock (ExtraCertificates)
            {
                if (ExtraCertificates.FirstOrDefault(c => Matches(c, id)) is { } extra)
                {
                    return extra;
                }
            }

            foreach (StoreLocation location in StoreLocations)
            {
                using X509Store store = new(StoreName.My, location);
                try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
                catch (CryptographicException) { continue; }
                // Prefer a copy that has the private key, when the same certificate is there twice.
                List<X509Certificate2> matches = [.. store.Certificates.Where(c => Matches(c, id))];
                if ((matches.FirstOrDefault(c => c.HasPrivateKey) ?? matches.FirstOrDefault()) is { } found)
                {
                    return found;
                }
            }
            return null;
        }

        private static bool Matches(X509Certificate2 certificate, X509IssuerSerial id) =>
            string.Equals(certificate.SerialNumber, id.SerialNumber, StringComparison.OrdinalIgnoreCase)
            && string.Equals(certificate.Issuer, id.IssuerName, StringComparison.OrdinalIgnoreCase);

        internal static string Describe(X509Certificate2 certificate) => $"\"{certificate.Subject}\" ({certificate.Thumbprint})";

        private static string Account() =>
            OperatingSystem.IsWindows() ? System.Security.Principal.WindowsIdentity.GetCurrent().Name : System.Environment.UserName;
    }
}