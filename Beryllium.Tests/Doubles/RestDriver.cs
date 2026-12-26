using Beryllium.API;
using Beryllium.Drivers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A <see cref="NullDriverBase"/> whose REST calls the tests make directly, with the client they give it.</summary>
    internal class RestDriver(Func<HttpClient>? client = null) : NullDriverBase
    {
        /// <summary>How often a client was asked for.</summary>
        public int ClientsCreated { get; private set; }

        /// <summary>A driver whose calls <paramref name="answer"/> answers, under <c>https://idm.example/api/</c>.</summary>
        public static RestDriver Answers(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
        {
            return new RestDriver(() => new HttpClient(new StubHttpHandler(answer)) { BaseAddress = new Uri("https://idm.example/api/") });
        }

        /// <summary>A driver whose calls all get <paramref name="response"/>.</summary>
        public static RestDriver Answers(HttpResponseMessage response)
        {
            return Answers((_, _) => Task.FromResult(response));
        }

        public Task Call(HttpMethod method, string url, object? body, CancellationToken cancellationToken)
        {
            return CallRestAsync(method, url, body, cancellationToken);
        }

        public Task<T?> Call<T>(HttpMethod method, string url, object? body, CancellationToken cancellationToken)
        {
            return CallRestAsync<T>(method, url, body, cancellationToken);
        }

        protected override HttpClient CreateHttpClient()
        {
            this.ClientsCreated++;
            return client is null ? base.CreateHttpClient() : client();
        }
    }
}