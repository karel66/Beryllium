using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using Beryllium.API;
using Beryllium.Handlers;

namespace Beryllium.Tests
{
    /// <summary>
    /// A test receiver for the users filter: it answers a change to a user's <c>groupMembership</c> with signed LDIF
    /// that makes each group's <c>member</c> follow, so a group added to the user gets the user as a member and a
    /// group removed loses it. eDirectory keeps the two sides apart over LDAP: writing <c>groupMembership</c> does
    /// not touch the group. It works in-process as the filter's <see cref="IHttpClientFactory"/>, checks each request's
    /// signature like a real receiver, and answers 401 to a request that fails the check, 204 when there is nothing to
    /// write. Other attributes, deletes and renames are left alone: eDirectory itself drops or renames the member
    /// values of a deleted or renamed user.
    /// </summary>
    internal sealed class GroupMembershipResponder(byte[] key, TimeProvider time) : HttpMessageHandler, IHttpClientFactory
    {
        public const string Attribute = "groupMembership";

        private readonly List<string> _scripts = [];
        private readonly Lock _lock = new();
        private int _requests;
        private int _refused;

        /// <summary>Requests received, signed or not.</summary>
        public int Requests => Volatile.Read(ref this._requests);

        /// <summary>Requests answered 401 because their signature did not check out.</summary>
        public int Refused => Volatile.Read(ref this._refused);

        /// <summary>The LDIF scripts answered so far, in order.</summary>
        public IReadOnlyList<string> Scripts
        {
            get
            {
                lock (this._lock)
                {
                    return [.. this._scripts];
                }
            }
        }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

        /// <summary>The LDIF that brings the groups in line with <paramref name="change"/>, or null when there is none.</summary>
        public static string? Script(RestEventPayload change)
        {
            if (change.ChangeType is not (DirectoryChangeType.Add or DirectoryChangeType.Modify))
            {
                return null;
            }

            StringBuilder ldif = new();
            foreach (AttributeChange attribute in change.AttributeChanges)
            {
                if (!string.Equals(attribute.Attribute, Attribute, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // DeleteAttribute comes without values; the DeleteValue events before it name the groups.
                foreach (string group in attribute.RemovedValues)
                {
                    Record(ldif, group, "delete", change.Dn);
                }
                foreach (string group in attribute.AddedValues)
                {
                    Record(ldif, group, "add", change.Dn);
                }
            }
            return ldif.Length == 0 ? null : "version: 1" + "\n" + ldif;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this._requests);
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            if (!Guid.TryParse(Header(request.Headers, BerylliumSignature.DeliveryIdHeader), out Guid deliveryId)
                || BerylliumSignature.Verify(key, Header(request.Headers, BerylliumSignature.TimestampHeader),
                    Header(request.Headers, BerylliumSignature.SignatureHeader), deliveryId, body, time.GetUtcNow(),
                    BerylliumSignature.DefaultTolerance) != SignatureCheck.Ok)
            {
                Interlocked.Increment(ref this._refused);
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            RestEventPayload change = JsonSerializer.Deserialize<RestEventPayload>(body, RestHandler.JsonOptions)!;
            if (Script(change) is not { } script)
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            lock (this._lock)
            {
                this._scripts.Add(script);
            }

            byte[] answer = Encoding.UTF8.GetBytes(script);
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = new ByteArrayContent(answer) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/ldif");
            (string timestamp, string signature) = BerylliumSignature.Sign(key, deliveryId, answer, time.GetUtcNow());
            response.Headers.Add(BerylliumSignature.TimestampHeader, timestamp);
            response.Headers.Add(BerylliumSignature.SignatureHeader, signature);
            return response;
        }

        private static void Record(StringBuilder ldif, string group, string operation, string user)
        {
            ldif.Append('\n');
            Line(ldif, "dn", group);
            ldif.Append("changetype: modify\n").Append(operation).Append(": member\n");
            Line(ldif, "member", user);
            ldif.Append("-\n");
        }

        /// <summary>One <c>name: value</c> line, base64 (<c>name:: ...</c>) when the value is not a plain LDIF string.</summary>
        private static void Line(StringBuilder ldif, string name, string value)
        {
            bool plain = value.Length > 0 && value[0] is not (' ' or ':' or '<') && value[^1] != ' '
                && value.All(static c => c is > '\0' and < '\u0080' and not '\r' and not '\n');
            ldif.Append(name).Append(plain ? ": " + value : ":: " + Convert.ToBase64String(Encoding.UTF8.GetBytes(value))).Append('\n');
        }

        private static string? Header(HttpRequestHeaders headers, string name) =>
            headers.TryGetValues(name, out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
    }
}