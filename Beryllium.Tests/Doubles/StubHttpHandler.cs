namespace Beryllium.Tests.Doubles
{
    /// <summary>Answers the requests of an <see cref="HttpClient"/> without a network, and notes whether it was disposed.</summary>
    internal sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer) : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return answer(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            this.Disposed = true;
            base.Dispose(disposing);
        }
    }
}