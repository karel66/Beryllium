using System.Text.Json;

using Beryllium.API;

namespace Beryllium.Tests.Plugin
{
    /// <summary>Writes a class of its own as JSON, with the default options and with its own, as a handler calling a web service does.</summary>
    public sealed class JsonHandler : IDirectoryChangeHandler
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            Body body = new(change.Dn);
            _ = JsonSerializer.Serialize(body);
            _ = JsonSerializer.Serialize(body, Web);
            return Task.FromResult<HandlerResponse?>(null);
        }

        private sealed record Body(string Dn);
    }
}