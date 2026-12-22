using System.Net.Sockets;

using Novell.Directory.Ldap;

namespace Beryllium.Ldap
{
    /// <summary>What kind of error an LDAP operation ended with, and how the log names it.</summary>
    internal static class LdapErrors
    {
        /// <summary>
        /// Errors of the connection rather than of the operation: the server or network dropped it (idle timeout,
        /// firewall, server restart) or it timed out.
        /// </summary>
        public static bool IsConnectionError(Exception ex) => ex switch
        {
            LdapException ldap => ldap.ResultCode is LdapException.ServerDown or LdapException.ConnectError or LdapException.LdapTimeout,
            IOException or SocketException or ObjectDisposedException => true,
            _ => false,
        };

        /// <summary>
        /// Errors worth trying again: about the server or the connection, not the entry. A refused bind is not one: trying
        /// it again and again could lock the account.
        /// </summary>
        public static bool IsTransient(Exception ex) =>
            IsConnectionError(ex) || ex is LdapException { ResultCode: LdapException.Busy or LdapException.Unavailable };

        /// <summary>The result code and the server's message: eDirectory's messages name the error, not the values.</summary>
        public static string Describe(Exception ex) => ex is LdapException ldap
            ? $"{ldap.ResultCode} {ldap.Message}{(string.IsNullOrEmpty(ldap.LdapErrorMessage) ? "" : $" ({ldap.LdapErrorMessage})")}"
            : ex.Message;
    }
}