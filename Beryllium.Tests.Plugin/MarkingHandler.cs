using Beryllium.API;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests.Plugin
{
    /// <summary>Creates the file of its <c>Disposed</c> setting when it is disposed; cannot be created when it has a <c>Fail</c> setting.</summary>
    public sealed class MarkingHandler : IDirectoryChangeHandler, IDisposable
    {
        private readonly string _file;

        public MarkingHandler(IConfigurationSection settings)
        {
            if (settings["Fail"] is { } reason)
            {
                throw new InvalidOperationException(reason);
            }
            this._file = settings["Disposed"]!;
        }

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.FromResult<HandlerResponse?>(null);

        public void Dispose() => File.WriteAllText(this._file, "");
    }
}