using System.Reflection;
using System.Text.Json;

namespace Beryllium.Handlers
{
    /// <summary>
    /// A handler assembly that was told to unload. .NET unloads it only when nothing refers to its types any more: a handler
    /// that leaves a timer, a thread or a static event subscription behind keeps it loaded, and its file locked.
    /// </summary>
    /// <param name="Path">The assembly's file.</param>
    /// <param name="Context">Its load context, tracked past finalization: until the context is gone, the file is locked.</param>
    /// <param name="MixedLibrary">The mixed (C++/CLI) library beside it, because of which it is never unloaded; or null.</param>
    internal sealed record UnloadingAssembly(string Path, WeakReference Context, string? MixedLibrary = null)
    {
        private static readonly TimeSpan CheckEvery = TimeSpan.FromMilliseconds(50);

        /// <summary>
        /// Empties the caches of <see cref="JsonSerializer"/>, which keep every class a handler wrote or read as JSON. .NET has
        /// this for hot reload and does not offer it otherwise; without it (null) such a handler stays loaded and is reported.
        /// </summary>
        private static readonly MethodInfo? ClearJsonCache = typeof(JsonSerializer).Assembly
            .GetType("System.Text.Json.JsonSerializerOptionsUpdateHandler")?
            .GetMethod("ClearCache", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, [typeof(Type[])]);

        public bool IsLoaded => this.Context.IsAlive;

        /// <summary>
        /// Waits until none of <paramref name="assemblies"/> that can be unloaded is loaded, or until <paramref name="timeout"/> is over. Runs the
        /// garbage collector, which would otherwise unload them only when it needs the memory.
        /// </summary>
        public static async Task WaitAsync(IReadOnlyList<UnloadingAssembly> assemblies, TimeSpan timeout)
        {
            _ = ClearJsonCache?.Invoke(null, [null]);
            long startedAt = TimeProvider.System.GetTimestamp();
            while (true)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect(); // a context is gone only after its finalizer has run
                if (!assemblies.Any(static a => a.IsLoaded && a.MixedLibrary is null))
                {
                    // Gone, but its files are released by finalizers that run after that. Waited for only now, since any other
                    // collection may have ended the context at any time; and once more for those that had to wait for others.
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    return;
                }
                if (TimeProvider.System.GetElapsedTime(startedAt) >= timeout)
                {
                    return;
                }
                await Task.Delay(CheckEvery);
            }
        }
    }
}