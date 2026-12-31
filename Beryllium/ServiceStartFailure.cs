using System.ServiceProcess;

using Microsoft.Extensions.Hosting.WindowsServices;

namespace Beryllium
{
    /// <summary>
    /// Ends a start that failed as a stop with an error, not as a crash. A process that ends with an unhandled exception,
    /// or that exits while the Service Control Manager (SCM) still counts it as starting or running, counts as a crash:
    /// Windows Error Reporting collects it, and the service's recovery actions start it again, which with invalid
    /// settings fails the same way, in a loop. A service that reports itself stopped with an error code is left stopped.
    /// The SCM logs the code in the System event log (event 7024), and recovery actions ignore it unless "Enable actions
    /// for stops with errors" is set.
    /// </summary>
    internal static class ServiceStartFailure
    {
        /// <summary>
        /// ERROR_BAD_CONFIGURATION: the settings are invalid, or the log or another file they name cannot be used. The
        /// SCM shows its Windows text, "The configuration data for this product is corrupt".
        /// </summary>
        public const int InvalidConfiguration = 1610;

        /// <summary>ERROR_EXCEPTION_IN_SERVICE: any other error at startup, such as a pending events database in use.</summary>
        public const int StartError = 1064;

        /// <summary>
        /// Reports a failure from before the host connected to the SCM, so <paramref name="exitCode"/> is the service's exit
        /// code, and <paramref name="message"/> goes to the Application event log too (source Beryllium, when Windows lets the
        /// service write there), where it is found when there is no log file. In a console run it does nothing, as the
        /// message has already been written to the console. Returns <paramref name="exitCode"/>, the process exit code.
        /// </summary>
        public static int Report(int exitCode, string message)
        {
            if (WindowsServiceHelpers.IsWindowsService())
            {
                using FailedStart service = new(exitCode, message);
                ServiceBase.Run(service);
            }

            return exitCode;
        }

        /// <summary>
        /// A service that connects to the SCM only to stop at once. Its OnStart throws: ServiceBase then writes the message
        /// to the event log (AutoLog, which ignores an event log it cannot write) and reports the service stopped, with the
        /// exit code set here. Stopping from OnStart by calling Stop would race with ServiceBase, which reports the service
        /// running once OnStart returns.
        /// </summary>
        private sealed class FailedStart : ServiceBase
        {
            private readonly int exitCode;

            private readonly string message;

            public FailedStart(int exitCode, string message)
            {
                this.exitCode = exitCode;
                this.message = message;
                this.ServiceName = Program.ServiceName;
            }

            protected override void OnStart(string[] args)
            {
                // Set here, after ServiceBase has set up the status it reports; it keeps a code that is not 0 when OnStart
                // throws, and reports 1064 (ERROR_EXCEPTION_IN_SERVICE) otherwise.
                this.ExitCode = this.exitCode;
                throw new InvalidOperationException(this.message);
            }
        }
    }
}