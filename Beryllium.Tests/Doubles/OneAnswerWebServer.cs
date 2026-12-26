using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A web server on this computer that gives every request the same answer, JSON unless told otherwise, and keeps the connection open, as real ones do.</summary>
    internal sealed class OneAnswerWebServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopped = new();
        private readonly string _json;
        private readonly string _head;
        private int _requests;

        /// <param name="json">The body.</param>
        /// <param name="head">The status and any more header lines, separated by line ends.</param>
        public OneAnswerWebServer(string json, string head = "200 OK")
        {
            this._json = json;
            this._head = head;
            this._listener.Start();
            this.Address = $"http://127.0.0.1:{((IPEndPoint)this._listener.LocalEndpoint).Port}/";
            _ = AcceptAsync();
        }

        public string Address { get; }

        /// <summary>How many requests it has answered.</summary>
        public int Requests => Volatile.Read(ref this._requests);

        public void Dispose()
        {
            this._stopped.Cancel();
            this._listener.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    _ = AnswerAsync(await this._listener.AcceptTcpClientAsync(this._stopped.Token));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // the test is over
            }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using TcpClient connection = client;
            try
            {
                using StreamReader reader = new(connection.GetStream(), Encoding.ASCII);
                while (true)
                {
                    int length = 0;
                    while (await reader.ReadLineAsync(this._stopped.Token) is { Length: > 0 } line)
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        {
                            length = int.Parse(line["Content-Length:".Length..]);
                        }
                    }
                    // Not asked for no characters at all: the reader would wait for the next request.
                    if (length > 0 && await reader.ReadBlockAsync(new char[length], this._stopped.Token) < length)
                    {
                        return;
                    }
                    _ = Interlocked.Increment(ref this._requests);
                    byte[] answer = Encoding.ASCII.GetBytes($"HTTP/1.1 {this._head}\r\nContent-Type: application/json\r\nContent-Length: {this._json.Length}\r\n\r\n{this._json}");
                    await connection.GetStream().WriteAsync(answer, this._stopped.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // the client closed the connection, or the test is over
            }
        }
    }
}