using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Beryllium.Commands
{
    /// <summary>The named pipe over which <c>--pause</c> and <c>--resume</c> reach the running service.</summary>
    internal static class ControlPipe
    {
        /// <summary>
        /// The pipe's name for a service with this pending-events folder. The folder tells services on one computer apart
        /// (with PersistPendingEvents on, two cannot share one), and the commands find it in the settings.
        /// </summary>
        public static string NameFor(string pendingEventsDirectory)
        {
            string folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Environment.ExpandEnvironmentVariables(pendingEventsDirectory)));
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(folder.ToUpperInvariant()));
            return $"Beryllium-{Convert.ToHexString(hash)[..16]}";
        }

        /// <summary>
        /// Only SYSTEM, administrators and the account the service runs as may open the pipe: whoever can may stop the
        /// delivery of changes. Without rules of its own any account could read from it. Sessions over the network are not
        /// refused, since PowerShell remoting is one, and an administrator can control the service remotely anyway.
        /// </summary>
        public static PipeSecurity Security()
        {
            PipeSecurity security = new();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (WellKnownSidType known in (WellKnownSidType[])[WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid])
            {
                security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(known, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }
            using WindowsIdentity service = WindowsIdentity.GetCurrent();
            security.AddAccessRule(new PipeAccessRule(service.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            return security;
        }
    }
}