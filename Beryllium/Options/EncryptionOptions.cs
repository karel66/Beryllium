namespace Beryllium.Options
{
    /// <summary>Settings for <c>Beryllium.exe --protect</c> (section <c>Beryllium:Encryption</c>).</summary>
    public sealed class EncryptionOptions
    {
        /// <summary>
        /// Certificates to encrypt passwords for, each a thumbprint (in LocalMachine\My or CurrentUser\My) or the path of a
        /// certificate file such as a .cer. A value decrypts with any of them, so listing the old and the new certificate
        /// while replacing one keeps every value readable.
        /// </summary>
        public List<string> Certificates { get; set; } = [];
    }
}