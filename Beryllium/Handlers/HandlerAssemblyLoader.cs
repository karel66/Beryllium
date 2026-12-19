using System.Reflection;
using System.Runtime.Loader;

using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Finds the handler class of a filter's assembly (<see cref="Options.MonitoredSearch.Assembly"/>). Each assembly
    /// file is loaded once, into a load context of its own (<see cref="HandlerLoadContext"/>), so handlers can bring
    /// their own dependencies without clashing with each other or with the service. The settings validation and the
    /// filters use the same instance, so the class checked at startup is the class the filters create.
    /// </summary>
    public sealed class HandlerAssemblyLoader(string baseDirectory)
    {
        private readonly Dictionary<string, Result> _loaded = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lock _lock = new();

        /// <summary>A loader that resolves a relative handlers path against the service's folder.</summary>
        public HandlerAssemblyLoader()
            : this(AppContext.BaseDirectory)
        {
        }

        private sealed record Result(Type? Type, string? Problem);

        /// <summary>
        /// The handler class of <paramref name="assembly"/> in <paramref name="handlersPath"/>. Throws
        /// <see cref="InvalidOperationException"/> with the reason when there is none (see <see cref="Problem"/>).
        /// </summary>
        public Type Resolve(string handlersPath, string? assembly)
        {
            Result result = Load(handlersPath, assembly);
            return result.Type ?? throw new InvalidOperationException(result.Problem);
        }

        /// <summary>
        /// Why <paramref name="assembly"/> has no usable handler class: not set, not a plain assembly name, no such file,
        /// it does not load, or it does not have exactly one public, non-abstract class implementing
        /// <see cref="IDirectoryChangeHandler"/>. Null when it has one.
        /// </summary>
        public string? Problem(string handlersPath, string? assembly) => Load(handlersPath, assembly).Problem;

        /// <summary>The folder handler assemblies are looked for in.</summary>
        public string Directory(string handlersPath) =>
            System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(handlersPath.Trim()), baseDirectory);

        private Result Load(string handlersPath, string? assembly)
        {
            if (string.IsNullOrWhiteSpace(assembly))
            {
                return new Result(null, "no Assembly is set; it is required (the name of the assembly whose handler gets the filter's changes).");
            }

            string name = assembly.Trim();
            if (name.IndexOfAny(['/', '\\', ':']) >= 0 || name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name is "." or "..")
            {
                return new Result(null, $"\"{assembly}\" is not an assembly name; give the name only, without folder (handler assemblies are in Handlers:Path).");
            }
            if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                return new Result(null, $"\"{assembly}\" ends with .dll; give the assembly name without it.");
            }

            string directory = Directory(handlersPath);
            string inFolder = System.IO.Path.Combine(directory, name, name + ".dll");
            string flat = System.IO.Path.Combine(directory, name + ".dll");
            string? path = File.Exists(inFolder) ? inFolder : File.Exists(flat) ? flat : null;
            if (path is null)
            {
                return new Result(null, $"neither {inFolder} nor {flat} exists.");
            }

            lock (this._lock)
            {
                if (!this._loaded.TryGetValue(path, out Result? result))
                {
                    result = FindHandler(path);
                    this._loaded[path] = result;
                }
                return result;
            }
        }

        private static Result FindHandler(string path)
        {
            Type[] types;
            try
            {
                Assembly loaded = new HandlerLoadContext(path).LoadFromAssemblyPath(path);
                types = loaded.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                string missing = string.Join("; ", ex.LoaderExceptions.OfType<Exception>().Select(e => e.Message).Distinct());
                return new Result(null, $"{path} does not load: {missing}");
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or FileNotFoundException or TypeLoadException)
            {
                return new Result(null, $"{path} does not load: {ex.Message}");
            }

            Type[] handlers = [.. types.Where(static t => t is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false }
                && typeof(IDirectoryChangeHandler).IsAssignableFrom(t))];
            if (handlers.Length == 1)
            {
                return new Result(handlers[0], null);
            }
            if (handlers.Length > 1)
            {
                return new Result(null, $"{path} has {handlers.Length} handler classes ({string.Join(", ", handlers.Select(t => t.FullName))}); it must have exactly one.");
            }

            // A class built against a Beryllium.API the service cannot share implements an interface of the same name
            // that is not the service's.
            Type? lookalike = types.FirstOrDefault(t => t.GetInterfaces().Any(i => i.FullName == typeof(IDirectoryChangeHandler).FullName));
            return new Result(null, lookalike is not null
                ? $"{lookalike.FullName} in {path} implements another {typeof(IDirectoryChangeHandler).FullName} than the service's; build it against the service's Beryllium.API ({typeof(IDirectoryChangeHandler).Assembly.GetName().Version}) or older."
                : $"{path} has no public class implementing {typeof(IDirectoryChangeHandler).FullName}.");
        }
    }

    /// <summary>
    /// The load context of one handler assembly. The service's own assemblies win: anything the service itself can load
    /// (Beryllium.API, Microsoft.Extensions.*, the framework) is shared, so the handler interface and the types passed to
    /// a handler's constructor are the service's. Anything else comes from the handler's folder, as its .deps.json (or,
    /// without one, the folder) says.
    /// </summary>
    internal sealed class HandlerLoadContext(string path) : AssemblyLoadContext(System.IO.Path.GetFileNameWithoutExtension(path))
    {
        private readonly AssemblyDependencyResolver _resolver = new(path);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            try
            {
                return Default.LoadFromAssemblyName(assemblyName);
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException)
            {
                // Not the service's (or a newer version than it has): the handler's own copy.
            }

            string? file = this._resolver.ResolveAssemblyToPath(assemblyName);
            return file is null ? null : LoadFromAssemblyPath(file);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? file = this._resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return file is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(file);
        }
    }
}