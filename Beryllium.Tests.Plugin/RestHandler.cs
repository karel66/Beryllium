using Beryllium.API;
using Beryllium.Drivers;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests.Plugin
{
    /// <summary>
    /// Sends a class of its own to the web service its <c>Target</c> setting names, and writes back the number in the answer,
    /// which it reads as another class of its own. Built like the example in the README.
    /// </summary>
    public sealed class RestHandler(IConfigurationSection settings) : NullDriverBase
    {
        private readonly Uri _target = new(settings["Target"] ?? throw new InvalidOperationException("Target is not set."));

        protected override async Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)
        {
            Created? created = await CallRestAsync<Created>(HttpMethod.Post, "people", new User(change.Dn), cancellationToken);
            _ = source.SetAttribute("employeeNumber", created!.Id);
        }

        protected override HttpClient CreateHttpClient()
        {
            HttpClient client = base.CreateHttpClient();
            client.BaseAddress = this._target;
            return client;
        }

        private sealed record User(string Dn);

        private sealed record Created(string Id);
    }
}