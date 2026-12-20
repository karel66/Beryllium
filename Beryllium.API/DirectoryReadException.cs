namespace Beryllium.API
{
    /// <summary>
    /// Thrown by <see cref="IDirectoryReader.ReadEntryAsync"/> when the server refused the read for a reason that
    /// trying again will not fix, such as the WriterAccount having no rights to the entry or a DN that does not parse.
    /// Like any exception other than <see cref="TransientHandlerException"/>, it drops the change when the handler lets
    /// it go.
    /// </summary>
    public sealed class DirectoryReadException(string message, int resultCode, Exception? innerException = null)
        : Exception(message, innerException)
    {
        /// <summary>The LDAP result code the server answered with (50 = insufficient access rights, 34 = invalid DN syntax, ...).</summary>
        public int ResultCode { get; } = resultCode;
    }
}