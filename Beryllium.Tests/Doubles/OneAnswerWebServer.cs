using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A web server on this computer that gives every request the same JSON answer and keeps the connection open, as real ones do.</summary>
    internal sealed class OneAnswerWebServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stopped = new();
        private readonly string _json;

        public OneAnswerWebServer(string json)
        {
            this._json = json;
            this._listener.Start();
            this.Address = $"http://127.0.0.1:{((IPEndPoint)this._listener.LocalEndpoint).Port}/";
            _ = AcceptAsync();
        }

        public string Address { get; }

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
                    if (await reader.ReadBlockAsync(new char[length], this._stopped.Token) < length)
                    {
                        return;
                    }
                    byte[] answer = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {this._json.Length}\r\n\r\n{this._json}");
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