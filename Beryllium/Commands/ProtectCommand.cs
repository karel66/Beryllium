using System.Security.Cryptography.X509Certificates;
using System.Text;

using Beryllium.Options;

namespace Beryllium.Commands
{
    /// <summary><c>Beryllium.exe --protect</c>: encrypts a password for Credentials:Password or WriterAccount:Password.</summary>
    internal static class ProtectCommand
    {
        public const string Name = "--protect";

        /// <summary>The option of <c>--protect</c> that names a certificate (a thumbprint or a certificate file).</summary>
        public const string CertificateOption = "--certificate";

        /// <summary>
        /// <c>Beryllium.exe --protect [--certificate &lt;thumbprint or .cer file&gt;]...</c>: without <c>--certificate</c>,
        /// encrypts for the certificates in Beryllium:Encryption:Certificates (appsettings.json and the server settings file).
        /// Returns the exit code.
        /// </summary>
        public static int Run(string[] args, TextReader input, TextWriter output, TextWriter error, bool interactive,
            IConfiguration? configuration = null)
        {
            List<string> names = [];
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == CertificateOption && i + 1 < args.Length)
                {
                    names.Add(args[++i]);
                    continue;
                }
                string problem = args[i] == CertificateOption ? $"{CertificateOption} needs a value" : $"Unknown argument \"{args[i]}\"";
                error.WriteLine($"{problem}. Usage: Beryllium.exe {Name} [{CertificateOption} <thumbprint or .cer file>]...");
                return 2;
            }

            List<X509Certificate2> certificates = [];
            try
            {
                if (names.Count == 0)
                {
                    configuration ??= Program.LoadServiceConfiguration();
                    EncryptionOptions encryption = new();
                    configuration.GetSection($"{BerylliumOptions.SectionName}:Encryption").Bind(encryption);
                    names.AddRange(encryption.Certificates.Where(c => !string.IsNullOrWhiteSpace(c)));
                }
                if (names.Count == 0)
                {
                    error.WriteLine($"No certificate to encrypt for. Set Beryllium:Encryption:Certificates (thumbprints or .cer files) " +
                                    $"in the settings, or pass {CertificateOption} <thumbprint or .cer file>.");
                    return 2;
                }

                foreach (string name in names)
                {
                    certificates.Add(ProtectedPassword.LoadCertificate(name));
                }

                return Encrypt(input, output, error, interactive, certificates);
            }
            catch (InvalidOperationException ex)
            {
                error.WriteLine(ex.Message);
                return 2;
            }
            finally
            {
                certificates.ForEach(c => c.Dispose());
            }
        }

        /// <summary>
        /// Reads a password (typed twice without echo, or one line from redirected input) and writes the value for
        /// Credentials:Password, encrypted for <paramref name="certificates"/>. Returns the exit code.
        /// </summary>
        internal static int Encrypt(TextReader input, TextWriter output, TextWriter error, bool interactive,
            IReadOnlyCollection<X509Certificate2> certificates)
        {
            string? password;
            if (interactive)
            {
                error.Write("Password: ");
                password = ReadHidden(error);
                error.Write("Again: ");
                if (ReadHidden(error) != password)
                {
                    error.WriteLine("The passwords differ; nothing was written.");
                    return 1;
                }
            }
            else
            {
                // Windows PowerShell starts piped text with a byte-order mark; it is never part of the password.
                password = input.ReadLine()?.TrimStart('\uFEFF');
            }

            if (string.IsNullOrEmpty(password))
            {
                error.WriteLine("No password given; nothing was written.");
                return 1;
            }
            output.WriteLine(ProtectedPassword.Protect(password, certificates));
            if (interactive)
            {
                error.WriteLine("Put this value in Credentials:Password or WriterAccount:Password. Only accounts that can use the private key of " +
                                string.Join(" or ", certificates.Select(ProtectedPassword.Describe)) + " can decrypt it.");
            }

            return 0;
        }

        private static string ReadHidden(TextWriter error)
        {
            StringBuilder text = new();
            while (true)
            {
                ConsoleKeyInfo key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    break;
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (text.Length > 0)
                    {
                        text.Length--;
                    }
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    _ = text.Append(key.KeyChar);
                }
            }
            error.WriteLine();
            return text.ToString();
        }
    }
}