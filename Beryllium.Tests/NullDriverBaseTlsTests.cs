using System.Security.Cryptography.X509Certificates;

using Beryllium.API;
using Beryllium.Drivers;
using Beryllium.Tests.Doubles;

namespace Beryllium.Tests
{
    /// <summary>REST calls over TLS to a server on this computer, whose certificate Windows does not trust.</summary>
    public sealed class NullDriverBaseTlsTests : IDisposable
    {
        private readonly X509Certificate2 _serverCertificate = TestCertificates.CreateForTls("127.0.0.1");
        private readonly X509Certificate2 _clientCertificate = TestCertificates.CreateForTls("Beryllium handler");

        private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        public void Dispose()
        {
            this._serverCertificate.Dispose();
            this._clientCertificate.Dispose();
        }

        [Fact]
        public async Task The_client_certificate_is_shown_to_the_service()
        {
            using OneAnswerWebServer server = new("{}", certificate: this._serverCertificate, clientCertificateRequired: true);
            await using TlsRestDriver driver = new(new RestSettings(new Uri(server.Address + "api"), this._clientCertificate, this._serverCertificate.Thumbprint));

            await driver.Call("people", Cancellation);

            Assert.Equal(this._clientCertificate.Thumbprint, server.ClientThumbprint);
            Assert.Equal("POST /api/people HTTP/1.1", server.LastRequest);
        }

        [Fact]
        public async Task Without_a_client_certificate_a_service_that_wants_one_gets_the_event_again()
        {
            using OneAnswerWebServer server = new("{}", certificate: this._serverCertificate, clientCertificateRequired: true);
            await using TlsRestDriver driver = new(new RestSettings(new Uri(server.Address), null, this._serverCertificate.Thumbprint));

            _ = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call("people", Cancellation));

            Assert.Equal(0, server.Requests);
        }

        [Fact]
        public async Task A_service_whose_certificate_Windows_does_not_trust_is_sent_nothing()
        {
            using OneAnswerWebServer server = new("{}", certificate: this._serverCertificate);
            await using TlsRestDriver driver = new(new RestSettings(new Uri(server.Address), this._clientCertificate));

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call("people", Cancellation));

            Assert.Contains("certificate", ex.Message); // the reason, not only that the connection failed
            Assert.Equal((0, null), (server.Requests, server.ClientThumbprint));
        }

        [Fact]
        public async Task A_service_with_another_certificate_than_the_pinned_one_is_sent_nothing()
        {
            using OneAnswerWebServer server = new("{}", certificate: this._serverCertificate);
            await using TlsRestDriver driver = new(new RestSettings(new Uri(server.Address), this._clientCertificate, this._clientCertificate.Thumbprint));

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call("people", Cancellation));

            Assert.Contains(this._serverCertificate.Thumbprint, ex.Message);
            Assert.Contains(this._clientCertificate.Thumbprint, ex.Message);
            Assert.Equal((0, null), (server.Requests, server.ClientThumbprint));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task With_certificates_a_whole_http_address_is_refused_and_sent_nothing(bool pinned)
        {
            using OneAnswerWebServer server = new("{}");
            await using TlsRestDriver driver = new(pinned
                ? new RestSettings(new Uri("https://idm.example"), null, this._serverCertificate.Thumbprint)
                : new RestSettings(new Uri("https://idm.example"), this._clientCertificate));

            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => driver.Call(server.Address + "people/7?key=Secret", Cancellation));

            Assert.Contains(server.Address + "people/7", ex.Message);
            Assert.DoesNotContain("Secret", ex.Message);
            Assert.Equal(0, server.Requests);
        }

        [Fact]
        public async Task Without_certificates_a_whole_http_address_can_be_called()
        {
            using OneAnswerWebServer server = new("{}");
            await using TlsRestDriver driver = new(new RestSettings(new Uri("https://idm.example")));

            await driver.Call(server.Address + "people", Cancellation);

            Assert.Equal(1, server.Requests);
        }

        [Theory]
        [InlineData("people?a=/b", "/api/v1/people?a=/b")]
        [InlineData("/people", "/api/v1/people")]
        [InlineData("//people/7", "/api/v1/people/7")]
        [InlineData("", "/api/v1/")]
        [InlineData("/", "/api/v1/")]
        [InlineData("/?a=b", "/api/v1/?a=b")]
        [InlineData("/users:sync", "/api/v1/users:sync")]
        [InlineData("/https://attacker.example/x", "/api/v1/https://attacker.example/x")] // from data: never another server
        [InlineData("/\\\\attacker.example\\x", "/api/v1///attacker.example/x")]
        public async Task The_url_of_a_call_is_added_to_the_Target_also_when_it_starts_with_a_slash(string url, string expected)
        {
            using OneAnswerWebServer server = new("{}");
            await using TlsRestDriver driver = new(new RestSettings(new Uri(server.Address + "api/v1")));

            await driver.Call(url, Cancellation);

            Assert.Equal($"POST {expected} HTTP/1.1", server.LastRequest);
        }

        [Fact]
        public async Task The_client_certificate_is_disposed_with_the_handler()
        {
            TlsRestDriver driver = new(new RestSettings(new Uri("https://idm.example"), this._clientCertificate));

            await driver.DisposeAsync();

            Assert.Equal(IntPtr.Zero, this._clientCertificate.Handle);
        }

        [Fact]
        public async Task The_client_certificate_is_disposed_also_when_the_client_fails_to_dispose()
        {
            FailingClientDriver driver = new(new RestSettings(new Uri("https://idm.example"), this._clientCertificate));
            await driver.Call("people", Cancellation);

            _ = await Assert.ThrowsAsync<InvalidOperationException>(async () => await driver.DisposeAsync());

            Assert.Equal(IntPtr.Zero, this._clientCertificate.Handle);
        }

        /// <summary>A handler with a client of its own, which fails when it is disposed.</summary>
        private sealed class FailingClientDriver(RestSettings settings) : NullDriverBase(settings)
        {
            public Task Call(string url, CancellationToken cancellationToken) => CallRestAsync(HttpMethod.Post, url, null, cancellationToken);

            protected override HttpClient CreateHttpClient() => new(new FailingMessageHandler()) { BaseAddress = new Uri("https://idm.example") };
        }

        private sealed class FailingMessageHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage());

            protected override void Dispose(bool disposing) => throw new InvalidOperationException("dispose failed");
        }
    }
}