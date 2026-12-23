namespace Beryllium.Options
{
    /// <summary>How the service calls the filters' handlers (section <c>Beryllium:Handlers</c>).</summary>
    public sealed class HandlersOptions
    {
        /// <summary>Longest <see cref="MaxRetryDelaySeconds"/> accepted (one day).</summary>
        public const int MaxMaxRetryDelaySeconds = 86_400;

        /// <summary>
        /// Longest wait between two calls for the same event after the handler failed transiently; the wait doubles from 1
        /// second up to this (also the cap for retrying write-back while eDirectory is down). 1 to
        /// <see cref="MaxMaxRetryDelaySeconds"/>.
        /// </summary>
        public int MaxRetryDelaySeconds { get; set; } = 300;

        /// <summary>Why the settings cannot be used; empty when they can.</summary>
        public IEnumerable<string> Problems()
        {
            if (this.MaxRetryDelaySeconds is < 1 or > MaxMaxRetryDelaySeconds)
            {
                yield return $"MaxRetryDelaySeconds {this.MaxRetryDelaySeconds} is not between 1 and {MaxMaxRetryDelaySeconds}.";
            }
        }
    }
}