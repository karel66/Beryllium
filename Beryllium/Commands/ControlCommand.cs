using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

using Beryllium.Handlers;
using Beryllium.Options;

namespace Beryllium.Commands
{
    /// <summary>
    /// <c>Beryllium.exe --pause</c> and <c>--resume</c>: ask the running service to unload its handlers, so that their files
    /// can be replaced, and to load them again (<see cref="HandlerControl"/>).
    /// </summary>
    internal static class ControlCommand
    {
        public const string PauseName = "--pause";
        public const string ResumeName = "--resume";

        private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(60);

        /// <summary>
        /// Sends the command <paramref name="name"/> and prints the answer. It takes no arguments: any is refused, never
        /// ignored. The answer is taken only from a pipe of one of the <paramref name="serviceAccounts"/> (tests; else
        /// <see cref="ControlPipe.ServiceAccounts"/>). Returns the exit code: 0 done, 1 paused but something is still loaded, 2 not done.
        /// </summary>
        public static int Run(string name, string[] args, TextWriter output, TextWriter error, IConfiguration? configuration = null,
            IReadOnlySet<SecurityIdentifier>? serviceAccounts = null)
        {
            if (args.Length > 0)
            {
                error.WriteLine($"Unknown argument \"{args[0]}\". Usage: Beryllium.exe {name}");
                return ControlResult.Refused;
            }

            string directory;
            try
            {
                // Only the setting that names the pipe: another one that is wrong is for the service to report.
                configuration ??= Program.LoadServiceConfiguration();
                string? setting = configuration.GetSection(BerylliumOptions.SectionName)[nameof(BerylliumOptions.PendingEventsDirectory)];
                directory = new BerylliumOptions { PendingEventsDirectory = setting ?? "" }.EffectivePendingEventsDirectory;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException) // or a folder that cannot be a path
            {
                error.WriteLine($"Cannot find the service from the settings: {ex.Message}");
                return ControlResult.Refused;
            }

            try
            {
                if (AskAsync(ControlPipe.NameFor(directory), name, serviceAccounts ?? ControlPipe.ServiceAccounts()).GetAwaiter().GetResult() is not { } result)
                {
                    error.WriteLine("The service ended the connection without an answer; see its log.");
                    return ControlResult.Refused;
                }
                TextWriter writer = result.ExitCode == ControlResult.Refused ? error : output;
                foreach (string line in result.Lines)
                {
                    writer.WriteLine(line);
                }
                return result.ExitCode;
            }
            catch (TimeoutException)
            {
                error.WriteLine($"No Beryllium service answers for the pending-events folder {directory}. It is not running, still starting, busy with another " +
                    "command, or was started with another PendingEventsDirectory.");
            }
            catch (UnauthorizedAccessException)
            {
                error.WriteLine("The service does not accept commands from this account; run it from an elevated prompt.");
            }
            catch (OperationCanceledException)
            {
                error.WriteLine($"The service did not answer within {AnswerTimeout.TotalSeconds:0} s; see its log.");
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                error.WriteLine($"The connection to the service failed: {ex.Message}");
            }
            return ControlResult.Refused;
        }

        private static async Task<ControlResult?> AskAsync(string pipeName, string request, IReadOnlySet<SecurityIdentifier> serviceAccounts)
        {
            // Identification: another process may have taken the name while the service was stopped. It may see who asks, but
            // not act as the administrator, which Windows lets the other end of a pipe do unless told otherwise.
            await using NamedPipeClientStream pipe = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(ConnectTimeout, CancellationToken.None);
            // The accounts were looked up before: that may take a while in a domain, and the service waits only so long for the request.
            SecurityIdentifier? owner = (SecurityIdentifier?)pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            if (owner is null || !serviceAccounts.Contains(owner))
            {
                return new ControlResult(ControlResult.Refused, [$"Nothing was done: the service's pipe is held by another process, of the account {owner}. " +
                    "Once that process has ended, the service takes the pipe within a minute."]);
            }
            using CancellationTokenSource limit = new(AnswerTimeout);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), limit.Token);
            using StreamReader reader = new(pipe, Encoding.UTF8, leaveOpen: true);
            string? answer = await reader.ReadLineAsync(limit.Token);
            return answer is null ? null : JsonSerializer.Deserialize<ControlResult>(answer);
        }
    }
}