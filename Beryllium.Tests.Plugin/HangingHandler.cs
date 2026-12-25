using Beryllium.API;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests.Plugin
{
    /// <summary>Does not come back from the constructor or from Dispose, as its <c>HangIn</c> setting says, for as long as the file of its <c>Until</c> setting exists.</summary>
    public sealed class HangingHandler : IDirectoryChangeHandler, IDisposable
    {
        private readonly IConfigurationSection _settings;

        public HangingHandler(IConfigurationSection settings)
        {
            this._settings = settings;
            Hang("constructor");
        }

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.FromResult<HandlerResponse?>(null);

        public void Dispose() => Hang("dispose");

        private void Hang(string where)
        {
            while (this._settings["HangIn"] == where && File.Exists(this._settings["Until"]))
            {
                Thread.Sleep(20);
            }
        }
    }
}