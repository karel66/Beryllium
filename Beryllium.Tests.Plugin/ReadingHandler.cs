using Beryllium.API;

namespace Beryllium.Tests.Plugin
{
    /// <summary>Takes the directory reader, which needs a WriterAccount with a password.</summary>
    public sealed class ReadingHandler(IDirectoryReader reader) : IDirectoryChangeHandler
    {
        public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            _ = await reader.ReadEntryAsync(change.Dn, [], cancellationToken);
            return null;
        }
    }
}