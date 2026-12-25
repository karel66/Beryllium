using System.IO.Pipes;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

using Microsoft.Win32;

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
        /// The accounts a pipe of the service can belong to. While the service is stopped any account can create a pipe of
        /// its name, but not one that belongs to SYSTEM, the administrators or another account. The service's account is the
        /// one a Windows service running this program has; for a console run it is the caller's.
        /// </summary>
        public static IReadOnlySet<SecurityIdentifier> ServiceAccounts()
        {
            using WindowsIdentity caller = WindowsIdentity.GetCurrent();
            return new HashSet<SecurityIdentifier>(AccountsOf(WindowsServices(), Environment.ProcessPath ?? ""))
            {
                new(WellKnownSidType.LocalSystemSid, null),
                new(WellKnownSidType.BuiltinAdministratorsSid, null),
                caller.User!,
            };
        }

        /// <summary>The accounts of those <paramref name="services"/> whose command runs <paramref name="program"/>.</summary>
        internal static IEnumerable<SecurityIdentifier> AccountsOf(IEnumerable<(string? Command, string? Account)> services, string program)
        {
            foreach ((string? command, string? account) in services)
            {
                string start = command?.TrimStart('"', ' ') ?? "";
                if (string.IsNullOrEmpty(account) || !start.StartsWith(program, StringComparison.OrdinalIgnoreCase)
                    || (start.Length > program.Length && start[program.Length] is not ('"' or ' ')))
                {
                    continue;
                }

                SecurityIdentifier? sid = null;
                try
                {
                    string name = account.StartsWith(@".\", StringComparison.Ordinal) ? Environment.MachineName + account[1..] : account;
                    sid = (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
                }
                catch (SystemException)
                {
                    // Such as LocalSystem, which is trusted anyway, or an account that was deleted (IdentityNotMappedException).
                    // Any other error too, as when the domain does not answer: it must not hide the other services' accounts.
                }
                if (sid is not null)
                {
                    yield return sid;
                }
            }
        }

        /// <summary>The command and account of every Windows service, from the registry, which only administrators can change there.</summary>
        private static IEnumerable<(string? Command, string? Account)> WindowsServices()
        {
            using RegistryKey? services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
            foreach (string name in services?.GetSubKeyNames() ?? [])
            {
                RegistryKey? service = null;
                try
                {
                    service = services!.OpenSubKey(name);
                }
                catch (SecurityException)
                {
                    // Not readable by this account.
                }
                using (service)
                {
                    yield return (service?.GetValue("ImagePath") as string, service?.GetValue("ObjectName") as string);
                }
            }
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