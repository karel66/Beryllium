using Beryllium.API;
using Beryllium.Drivers;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests.Plugin
{
    /// <summary>
    /// Sends a class of its own to the web service its <c>Target</c> setting names, and writes back the number in the answer,
    /// which it reads as another class of its own.
    /// </summary>
    public sealed class RestHandler(IConfigurationSection settings) : NullDriverBase
    {
        protected override async Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)
        {
            Created? created = await CallRestAsync<Created>(HttpMethod.Post, settings["Target"]!, new User(change.Dn), cancellationToken);
            _ = source.SetAttribute("employeeNumber", created!.Id);
        }

        private sealed record User(string Dn);

        private sealed record Created(string Id);
    }
}