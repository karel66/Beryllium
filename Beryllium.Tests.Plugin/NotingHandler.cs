using Beryllium.API;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests.Plugin
{
    /// <summary>Adds a line with its <c>Tag</c> setting and the entry's DN to the file of its <c>Notes</c> setting for every change.</summary>
    public sealed class NotingHandler(IConfigurationSection settings) : IDirectoryChangeHandler
    {
        public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            await File.AppendAllLinesAsync(settings["Notes"]!, [$"{settings["Tag"]} {change.Dn}"], cancellationToken);
            return null;
        }
    }
}