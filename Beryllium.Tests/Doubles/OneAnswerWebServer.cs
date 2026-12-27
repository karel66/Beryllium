using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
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
        private readonly X509Certificate2? _certificate;
        private readonly bool _clientCertificateRequired;
        private int _requests;

        /// <param name="json">The body.</param>
        /// <param name="head">The status and any more header lines, separated by line ends.</param>
        /// <param name="certificate">The server's certificate, for https; without one it is an http server.</param>
        /// <param name="clientCertificateRequired">Whether it refuses clients that show no certificate. It accepts any.</param>
        public OneAnswerWebServer(string json, string head = "200 OK", X509Certificate2? certificate = null, bool clientCertificateRequired = false)
        {
            this._json = json;
            this._head = head;
            this._certificate = certificate;
            this._clientCertificateRequired = clientCertificateRequired;
            this._listener.Start();
            this.Address = $"{(certificate is null ? "http" : "https")}://127.0.0.1:{((IPEndPoint)this._listener.LocalEndpoint).Port}/";
            _ = AcceptAsync();
        }

        public string Address { get; }

        /// <summary>How many requests it has answered.</summary>
        public int Requests => Volatile.Read(ref this._requests);

        /// <summary>The thumbprint of the certificate the last client showed; null when it showed none.</summary>
        public string? ClientThumbprint { get; private set; }

        /// <summary>The first line of the last request.</summary>
        public string? LastRequest { get; private set; }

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
                await using Stream stream = await OpenAsync(connection);
                using StreamReader reader = new(stream, Encoding.ASCII);
                while (true)
                {
                    int length = 0;
                    string? request = await reader.ReadLineAsync(this._stopped.Token);
                    if (request is null)
                    {
                        return;
                    }
                    this.LastRequest = request;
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
                    await stream.WriteAsync(answer, this._stopped.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or AuthenticationException)
            {
                // the client closed the connection or did not accept the certificate, or the test is over
            }
        }

        private async Task<Stream> OpenAsync(TcpClient connection)
        {
            if (this._certificate is null)
            {
                return connection.GetStream();
            }

            SslStream tls = new(connection.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = this._certificate,
                ClientCertificateRequired = this._clientCertificateRequired,
                RemoteCertificateValidationCallback = (_, client, _, _) =>
                {
                    this.ClientThumbprint = client?.GetCertHashString();
                    return client is not null || !this._clientCertificateRequired;
                },
            }, this._stopped.Token);
            return tls;
        }
    }
}