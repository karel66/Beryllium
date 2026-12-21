using Beryllium.Handlers;

namespace Beryllium.Options
{
    /// <summary>The filters' handler assemblies (section <c>Beryllium:Handlers</c>, see <see cref="HandlerAssemblyLoader"/>).</summary>
    public sealed class HandlersOptions
    {
        /// <summary>Longest <see cref="MaxRetryDelaySeconds"/> accepted (one day).</summary>
        public const int MaxMaxRetryDelaySeconds = 86_400;

        /// <summary>
        /// Folder of the handler assemblies, relative to the service's folder unless rooted; environment variables are
        /// expanded. A filter's <see cref="FilterOptions.Assembly"/> <c>X</c> is loaded from <c>X\X.dll</c> in it (a folder
        /// per handler, with its dependencies), or else from <c>X.dll</c>.
        /// </summary>
        public string Path { get; set; } = "Handlers";

        /// <summary>
        /// Longest wait between two calls for the same event after the handler failed transiently; the wait doubles from 1
        /// second up to this (also the cap for retrying write-back while eDirectory is down). 1 to
        /// <see cref="MaxMaxRetryDelaySeconds"/>.
        /// </summary>
        public int MaxRetryDelaySeconds { get; set; } = 300;

        /// <summary>Why the settings cannot be used; empty when they can.</summary>
        public IEnumerable<string> Problems()
        {
            if (string.IsNullOrWhiteSpace(this.Path))
            {
                yield return "Path is empty; it names the folder of the handler assemblies.";
            }
            if (this.MaxRetryDelaySeconds is < 1 or > MaxMaxRetryDelaySeconds)
            {
                yield return $"MaxRetryDelaySeconds {this.MaxRetryDelaySeconds} is not between 1 and {MaxMaxRetryDelaySeconds}.";
            }
        }
    }
}