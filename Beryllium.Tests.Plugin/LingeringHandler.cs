using Beryllium.API;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests.Plugin
{
    /// <summary>Leaves a thread behind that runs for as long as the file of its <c>Until</c> setting exists, so its assembly does not unload.</summary>
    public sealed class LingeringHandler : IDirectoryChangeHandler
    {
        public LingeringHandler(IConfigurationSection settings)
        {
            string file = settings["Until"]!;
            new Thread(() =>
            {
                while (File.Exists(file))
                {
                    Thread.Sleep(20);
                }
            }) { IsBackground = true }.Start();
        }

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.FromResult<HandlerResponse?>(null);
    }
}