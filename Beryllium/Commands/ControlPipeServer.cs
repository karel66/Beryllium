using System.IO.Pipes;
using System.Text;
using System.Text.Json;

using Beryllium.Handlers;

namespace Beryllium.Commands
{
    /// <summary>
    /// Answers the <see cref="ControlCommand"/>s, one at a time, for as long as the service runs: a line with the request,
    /// then a line with the <see cref="ControlResult"/> as JSON. When the pipe cannot be opened the service runs without the
    /// commands and tries again now and then.
    /// </summary>
    /// <param name="pendingEventsDirectory">Names the pipe (<see cref="ControlPipe.NameFor"/>).</param>
    /// <param name="requests">What to do for each request.</param>
    internal sealed class ControlPipeServer(string pendingEventsDirectory, IReadOnlyDictionary<string, Func<Task<ControlResult>>> requests,
        ILogger<ControlPipeServer> logger) : BackgroundService
    {
        private const int MaxRequestBytes = 64;
        private static readonly TimeSpan OpenAgainAfter = TimeSpan.FromSeconds(30);

        /// <summary>How long a client may take to send its request, and to read the answer (tests).</summary>
        internal TimeSpan ClientTimeout { get; init; } = TimeSpan.FromSeconds(5);

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            string name = ControlPipe.NameFor(pendingEventsDirectory);
            bool warned = false;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    // The first instance only: a name another process has taken is not to be shared with it. This one is kept
                    // open between the clients, so nobody can take the name in between.
                    await using NamedPipeServerStream pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, inBufferSize: 0, outBufferSize: 0, ControlPipe.Security());
                    warned = false;
                    while (true)
                    {
                        await pipe.WaitForConnectionAsync(stoppingToken);
                        await ServeAsync(pipe, stoppingToken);
                        pipe.Disconnect();
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!warned)
                    {
                        logger.LogWarning(ex, "The pipe {Pipe} for --pause and --resume cannot be used; the service runs without these commands until it can", name);
                        warned = true;
                    }
                }
                await Task.Delay(OpenAgainAfter, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }

        /// <summary>One client: its request, and the answer. A client that leaves early or sends nothing is let go; what it asked for is still done.</summary>
        private async Task ServeAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
        {
            try
            {
                string? request = await ReadRequestAsync(pipe, stoppingToken);
                if (request is null)
                {
                    return;
                }

                ControlResult result = requests.TryGetValue(request, out Func<Task<ControlResult>>? run)
                    ? await Task.Run(() => RunAsync(run), CancellationToken.None).WaitAsync(stoppingToken) // on another thread: a handler's constructor may block it
                    : new ControlResult(ControlResult.Refused, ["The service does not know this command; it may be another version."]);

                using CancellationTokenSource limit = Limit(stoppingToken);
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result) + "\n"), limit.Token);
                // Until the client has read it and closed its end: a disconnect would discard the answer.
                _ = await pipe.ReadAsync(new byte[1], limit.Token);
            }
            catch (IOException ex)
            {
                logger.LogDebug(ex, "The client of the control pipe left");
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogDebug("The client of the control pipe took too long");
            }
        }

        private async Task<ControlResult> RunAsync(Func<Task<ControlResult>> run)
        {
            try
            {
                return await run();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "A command failed");
                return new ControlResult(ControlResult.Refused, [$"The command failed: {ex.Message} The service's log has more."]);
            }
        }

        /// <summary>The line the client sends, or null when it sends none, or too much.</summary>
        private async Task<string?> ReadRequestAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
        {
            using CancellationTokenSource limit = Limit(stoppingToken);
            byte[] buffer = new byte[MaxRequestBytes];
            int length = 0;
            while (length < buffer.Length)
            {
                int read = await pipe.ReadAsync(buffer.AsMemory(length), limit.Token);
                if (read == 0)
                {
                    return null;
                }
                length += read;
                int end = Array.IndexOf(buffer, (byte)'\n', 0, length);
                if (end >= 0)
                {
                    return Encoding.UTF8.GetString(buffer, 0, end);
                }
            }
            return null;
        }

        private CancellationTokenSource Limit(CancellationToken stoppingToken)
        {
            CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            limit.CancelAfter(this.ClientTimeout);
            return limit;
        }
    }
}