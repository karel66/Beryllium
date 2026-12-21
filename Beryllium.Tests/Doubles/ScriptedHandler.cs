using Beryllium.API;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A handler that runs the given steps in turn, one per call (the last one again when they run out).</summary>
    internal sealed class ScriptedHandler(params Func<DirectoryChangeEvent, CancellationToken, Task<HandlerResponse?>>[] steps) : IDirectoryChangeHandler
    {
        private int _calls;

        public int Calls => Volatile.Read(ref this._calls);

        public static Func<DirectoryChangeEvent, CancellationToken, Task<HandlerResponse?>> Returns(HandlerResponse? response = null) =>
            (_, _) => Task.FromResult(response);

        public static Func<DirectoryChangeEvent, CancellationToken, Task<HandlerResponse?>> Throws(Exception exception) =>
            (_, _) => Task.FromException<HandlerResponse?>(exception);

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            int call = Interlocked.Increment(ref this._calls);
            return steps[Math.Min(call, steps.Length) - 1](change, cancellationToken);
        }
    }
}