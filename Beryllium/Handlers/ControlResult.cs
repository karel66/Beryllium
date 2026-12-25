namespace Beryllium.Handlers
{
    /// <summary>What <see cref="HandlerControl"/> did, for the command that asked: its exit code and the lines it prints.</summary>
    internal sealed record ControlResult(int ExitCode, IReadOnlyList<string> Lines)
    {
        /// <summary>Done.</summary>
        public const int Done = 0;

        /// <summary>Paused, but an assembly is still loaded or a call goes on.</summary>
        public const int StillLoaded = 1;

        /// <summary>Nothing changed.</summary>
        public const int Refused = 2;
    }
}