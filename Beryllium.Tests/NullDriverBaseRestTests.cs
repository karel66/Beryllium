using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using Beryllium.API;
using Beryllium.Tests.Doubles;

namespace Beryllium.Tests
{
    public sealed class NullDriverBaseRestTests
    {
        private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        private sealed record User(string Id, string? FullName = null);

        [Fact]
        public async Task The_body_is_sent_as_JSON_and_the_answer_read_from_it()
        {
            string sent = "";
            await using RestDriver driver = RestDriver.Answers(async (request, ct) =>
            {
                sent = $"{request.Method} {request.RequestUri} {request.Content!.Headers.ContentType} {await request.Content.ReadAsStringAsync(ct)}";
                return Json("""{"id":"42","fullName":"Jane","more":1}""", HttpStatusCode.Created);
            });

            User? user = await driver.Call<User>(HttpMethod.Post, "users", new User("1", "Jõe"), Cancellation);

            Assert.Equal(new User("42", "Jane"), user);
            Assert.StartsWith("POST https://idm.example/api/users application/json", sent);
            Assert.Equal(new User("1", "Jõe"), JsonSerializer.Deserialize<User>(sent[sent.IndexOf('{')..], JsonSerializerOptions.Web));
            Assert.Contains("\"fullName\"", sent);
        }

        [Fact]
        public async Task Without_a_body_none_is_sent()
        {
            bool? hasContent = null;
            await using RestDriver driver = RestDriver.Answers((request, _) =>
            {
                hasContent = request.Content is not null;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            });

            await driver.Call(HttpMethod.Delete, "users/1", null, Cancellation);

            Assert.False(hasContent);
        }

        [Fact]
        public async Task An_answer_without_a_body_is_null()
        {
            await using RestDriver driver = RestDriver.Answers((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)));

            Assert.Null(await driver.Call<User>(HttpMethod.Get, "users/1", null, Cancellation));
        }

        /// <summary>.NET knows no "utf8" and, without a package, no "windows-1252".</summary>
        [Theory]
        [InlineData("utf8", "utf-8")]
        [InlineData("\"utf-8\"", "utf-8")]
        [InlineData("windows-1252", "utf-8")]
        [InlineData("iso-8859-1", "iso-8859-1")]
        [InlineData("utf-16", "utf-16")]
        public async Task An_answer_is_read_whatever_its_charset_is_called(string charset, string encoding)
        {
            Encoding written = Encoding.GetEncoding(encoding);
            ByteArrayContent content = new([.. written.GetPreamble(), .. written.GetBytes("""{"id":"42","fullName":"Jõe"}""")]);
            Assert.True(content.Headers.TryAddWithoutValidation("Content-Type", $"application/json; charset={charset}"));
            await using RestDriver driver = RestDriver.Answers(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

            Assert.Equal(new User("42", "Jõe"), await driver.Call<User>(HttpMethod.Get, "users/42", null, Cancellation));
        }

        /// <summary>Followed, a redirect would send a POST on as a GET without its body, and the page's 200 would count as success.</summary>
        [Theory]
        [InlineData("301 Moved Permanently")]
        [InlineData("302 Found")]
        [InlineData("307 Temporary Redirect")]
        public async Task A_redirect_is_not_followed_but_fails_the_event(string status)
        {
            using OneAnswerWebServer landing = new("{}");
            using OneAnswerWebServer server = new("{}", $"{status}\r\nLocation: {landing.Address}login");
            await using RestDriver driver = new();

            HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => driver.Call(HttpMethod.Post, server.Address, new User("1"), Cancellation));

            Assert.Equal(status[..3], ((int)ex.StatusCode!).ToString());
            Assert.Equal((1, 0), (server.Requests, landing.Requests));
        }

        [Fact]
        public async Task An_answer_nobody_reads_need_not_be_JSON()
        {
            await using RestDriver driver = RestDriver.Answers(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<ok/>") });

            await driver.Call(HttpMethod.Post, "users", null, Cancellation);
        }

        [Fact]
        public async Task An_answer_that_is_not_JSON_fails_the_event()
        {
            await using RestDriver driver = RestDriver.Answers(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") });

            _ = await Assert.ThrowsAsync<JsonException>(() => driver.Call<User>(HttpMethod.Get, "users", null, Cancellation));
        }

        [Theory]
        [InlineData(408)]
        [InlineData(429)]
        [InlineData(502)]
        [InlineData(503)]
        [InlineData(504)]
        public async Task A_service_that_is_busy_or_down_gets_the_event_again(int status)
        {
            await using RestDriver driver = RestDriver.Answers(new HttpResponseMessage((HttpStatusCode)status));

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call(HttpMethod.Post, "users", null, Cancellation));

            Assert.Null(ex.RetryAfter);
            Assert.Contains(status.ToString(), ex.Message);
        }

        [Theory]
        [InlineData(304)]
        [InlineData(400)]
        [InlineData(401)]
        [InlineData(404)]
        [InlineData(409)]
        [InlineData(500)]
        [InlineData(501)]
        public async Task Any_other_status_fails_the_event_and_tells_the_handler_which(int status)
        {
            await using RestDriver driver = RestDriver.Answers(new HttpResponseMessage((HttpStatusCode)status));

            HttpRequestException ex = await Assert.ThrowsAsync<HttpRequestException>(() => driver.Call<User>(HttpMethod.Get, "users", null, Cancellation));

            Assert.Equal((HttpStatusCode)status, ex.StatusCode);
        }

        [Theory]
        [InlineData(400)]
        [InlineData(503)]
        public async Task An_error_names_the_address_but_no_values(int status)
        {
            await using RestDriver driver = RestDriver.Answers((_, _) => Task.FromResult(Json("""{"error":"Secret3"}""", (HttpStatusCode)status)));

            Exception ex = await Assert.ThrowsAnyAsync<Exception>(() =>
                driver.Call(HttpMethod.Put, "https://bob:Secret1@idm.example/users/7?key=Secret2", new User("Secret4"), Cancellation));

            Assert.Contains("PUT https://idm.example/users/7", ex.Message);
            Assert.Contains(status.ToString(), ex.Message);
            Assert.DoesNotContain("Secret", ex.ToString());
        }

        [Fact]
        public async Task The_wait_the_service_asks_for_is_kept()
        {
            HttpResponseMessage response = new(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
            await using RestDriver driver = RestDriver.Answers(response);

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call(HttpMethod.Get, "users", null, Cancellation));

            Assert.Equal(TimeSpan.FromSeconds(90), ex.RetryAfter);
        }

        [Theory]
        [InlineData(600, 500, 600)]
        [InlineData(-600, 0, 0)]
        public async Task A_wait_given_as_a_date_counts_from_now(int seconds, int atLeast, int atMost)
        {
            HttpResponseMessage response = new(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(seconds));
            await using RestDriver driver = RestDriver.Answers(response);

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call(HttpMethod.Get, "users", null, Cancellation));

            Assert.InRange(ex.RetryAfter!.Value, TimeSpan.FromSeconds(atLeast), TimeSpan.FromSeconds(atMost));
        }

        [Fact]
        public async Task A_service_that_cannot_be_reached_gets_the_event_again()
        {
            using TcpListener closed = new(IPAddress.Loopback, 0);
            closed.Start();
            int port = ((IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            await using RestDriver driver = new();

            TransientHandlerException ex = await Assert.ThrowsAsync<TransientHandlerException>(() =>
                driver.Call(HttpMethod.Get, $"http://127.0.0.1:{port}/users?key=Secret", null, Cancellation));

            Assert.DoesNotContain("Secret", ex.ToString());
        }

        [Fact]
        public async Task A_timeout_gets_the_event_again()
        {
            await using RestDriver driver = new(() => new HttpClient(new StubHttpHandler(NeverAnswers)) { Timeout = TimeSpan.FromMilliseconds(50) });

            _ = await Assert.ThrowsAsync<TransientHandlerException>(() => driver.Call(HttpMethod.Get, "https://idm.example", null, Cancellation));
        }

        [Fact]
        public async Task An_answer_too_large_for_the_client_fails_the_event()
        {
            await using RestDriver driver = new(() => new HttpClient(new StubHttpHandler(static (_, _) => Task.FromResult(Json("[1,2,3,4,5,6,7,8]"))))
            {
                MaxResponseContentBufferSize = 5,
            });

            _ = await Assert.ThrowsAsync<HttpRequestException>(() => driver.Call(HttpMethod.Get, "https://idm.example", null, Cancellation));
        }

        [Fact]
        public async Task A_call_ends_when_the_event_is_cancelled()
        {
            using CancellationTokenSource stop = new();
            await using RestDriver driver = RestDriver.Answers(NeverAnswers);

            Task call = driver.Call(HttpMethod.Get, "users", null, stop.Token);
            await stop.CancelAsync();

            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10), Cancellation));
        }

        private static async Task<HttpResponseMessage> NeverAnswers(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }

        [Fact]
        public async Task Calls_made_at_once_share_one_client()
        {
            await using RestDriver driver = RestDriver.Answers(static (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));

            await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => driver.Call(HttpMethod.Get, "users", null, Cancellation), Cancellation)));

            Assert.Equal(1, driver.ClientsCreated);
        }

        [Fact]
        public async Task Disposing_the_handler_disposes_its_client_and_ends_its_calls()
        {
            StubHttpHandler http = new(static (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
            RestDriver driver = new(() => new HttpClient(http));
            await driver.Call(HttpMethod.Get, "https://idm.example", null, Cancellation);

            await driver.DisposeAsync();
            await driver.DisposeAsync();

            Assert.True(http.Disposed);
            _ = await Assert.ThrowsAsync<ObjectDisposedException>(() => driver.Call(HttpMethod.Get, "https://idm.example", null, Cancellation));
        }

        [Fact]
        public async Task A_handler_that_calls_nothing_makes_no_client()
        {
            RestDriver driver = new();

            await driver.DisposeAsync();

            Assert.Equal(0, driver.ClientsCreated);
        }

        [Fact]
        public async Task The_handlers_own_cleanup_runs_first_and_can_still_call()
        {
            StubHttpHandler http = new(static (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)));
            CleaningDriver driver = new(() => new HttpClient(http));

            _ = await Assert.ThrowsAsync<InvalidOperationException>(() => driver.DisposeAsync().AsTask());

            Assert.Equal(["DisposeHandlerAsync", "Dispose"], driver.Cleaned);
            Assert.True(http.Disposed); // although the cleanup failed
        }

        [Fact]
        public async Task A_Dispose_that_calls_DisposeAsync_does_not_go_round_in_circles()
        {
            ForwardingDriver driver = new();

            await driver.DisposeAsync();

            Assert.Equal(1, driver.Disposals);
        }

        /// <summary>Offers both kinds of disposal by forwarding one to the other. It gives up at some point, since a stack overflow would end the test run.</summary>
        private sealed class ForwardingDriver : RestDriver, IDisposable
        {
            public int Disposals { get; private set; }

            public void Dispose()
            {
                if (++this.Disposals < 5)
                {
                    DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
            }
        }

        /// <summary>Has both kinds of cleanup; its <c>Dispose</c> fails.</summary>
        private sealed class CleaningDriver(Func<HttpClient> client) : RestDriver(client), IDisposable
        {
            public List<string> Cleaned { get; } = [];

            protected override async ValueTask DisposeHandlerAsync()
            {
                await Call(HttpMethod.Post, "https://idm.example/logout", null, Cancellation);
                this.Cleaned.Add(nameof(DisposeHandlerAsync));
            }

            public void Dispose()
            {
                this.Cleaned.Add(nameof(Dispose));
                throw new InvalidOperationException("cleanup failed");
            }
        }
    }
}