using System.Reflection;
using System.Runtime.CompilerServices;

using Beryllium.API;
using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Finds a filter's handler class (<see cref="FilterOptions.HandlerClass"/>) in its assembly
    /// (<see cref="FilterOptions.HandlerAssembly"/>). Each assembly file is loaded once, into a load context of its own
    /// (<see cref="HandlerLoadContext"/>), so handlers can bring their own dependencies without clashing with each other or
    /// with the service. The settings validation and the filters use the same instance, so the class checked at startup is
    /// the class the filters create. A pause of the handlers unloads them all (<see cref="Unload"/>); what is asked for after
    /// that is loaded anew.
    /// </summary>
    public sealed class HandlerAssemblyLoader
    {
        private readonly Dictionary<string, Loaded> _loaded = new(StringComparer.OrdinalIgnoreCase);
        private readonly Lock _lock = new();

        /// <summary>
        /// A file asked for: its assembly, or why it does not load. The context is null when it could not even be made; one
        /// whose file did not load is kept too, so that it is unloaded with the others.
        /// </summary>
        private readonly record struct Loaded(HandlerLoadContext? Context, Assembly? Assembly, string? Problem);

        /// <summary>The class, or the setting that is wrong and why.</summary>
        private readonly record struct Result(Type? Type, string Setting = "", string Problem = "");

        /// <summary>
        /// The class <paramref name="handlerClass"/> of the file <paramref name="assembly"/>. Throws
        /// <see cref="InvalidOperationException"/> with the reason when it cannot be used (see <see cref="Problem"/>).
        /// </summary>
        public Type Resolve(string? assembly, string? handlerClass)
        {
            Result result = Find(assembly, handlerClass);
            return result.Type ?? throw new InvalidOperationException($"{result.Setting}: {result.Problem}");
        }

        /// <summary>
        /// Why there is no usable handler class, and the setting to correct. <see cref="FilterOptions.HandlerAssembly"/>: not a
        /// full path, no such file, or it does not load. <see cref="FilterOptions.HandlerClass"/>: no such class, it does
        /// not load, or it is not a public, non-abstract class implementing <see cref="IDirectoryChangeHandler"/>. Null when
        /// the class can be used.
        /// </summary>
        public (string Setting, string Text)? Problem(string? assembly, string? handlerClass)
        {
            Result result = Find(assembly, handlerClass);
            return result.Type is null ? (result.Setting, result.Problem) : null;
        }

        /// <summary>
        /// Forgets every assembly and starts to unload it. Each stays loaded for as long as anything refers to its types, a
        /// handler above all (see <see cref="UnloadingAssembly"/>). One with a mixed library cannot be unloaded: it is named
        /// and kept.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)] // a caller's stack frame must not keep a context alive
        internal IReadOnlyList<UnloadingAssembly> Unload()
        {
            List<UnloadingAssembly> unloading = [];
            lock (this._lock)
            {
                foreach ((string path, Loaded loaded) in this._loaded.ToArray())
                {
                    if (loaded is { Context: { IsCollectible: false } kept, Assembly: not null })
                    {
                        unloading.Add(new UnloadingAssembly(path, new WeakReference(kept), kept.MixedLibrary));
                        continue; // kept: its locked files cannot have changed, and loading them again would only add a copy
                    }
                    if (loaded.Context is { IsCollectible: true } context)
                    {
                        unloading.Add(new UnloadingAssembly(path, new WeakReference(context, trackResurrection: true)));
                        context.Unload();
                    }
                    _ = this._loaded.Remove(path);
                }
            }
            return unloading;
        }

        private Result Find(string? assembly, string? handlerClass)
        {
            string expanded = Environment.ExpandEnvironmentVariables(assembly?.Trim() ?? "");
            if (!Path.IsPathFullyQualified(expanded))
            {
                return new Result(null, nameof(FilterOptions.HandlerAssembly),
                    $"\"{assembly}\" is not a full path; give the whole path of the .dll file, such as C:\\Services\\Handlers\\Acme.Handlers.dll.");
            }

            string path;
            try
            {
                path = Path.GetFullPath(expanded);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new Result(null, nameof(FilterOptions.HandlerAssembly), $"it is not a path that can be used: {ex.Message}");
            }
            if (!File.Exists(path))
            {
                return new Result(null, nameof(FilterOptions.HandlerAssembly), $"there is no file {path}.");
            }

            Loaded loaded;
            lock (this._lock)
            {
                if (!this._loaded.TryGetValue(path, out loaded))
                {
                    loaded = Load(path);
                    this._loaded[path] = loaded;
                }
            }
            return loaded.Assembly is null
                ? new Result(null, nameof(FilterOptions.HandlerAssembly), loaded.Problem!)
                : FindClass(loaded.Assembly, path, handlerClass?.Trim() ?? "");
        }

        private static Loaded Load(string path)
        {
            HandlerLoadContext? context = null;
            try
            {
                context = HandlerLoadContext.For(path);
                return new Loaded(context, context.LoadFromAssemblyPath(path), null);
            }
            // IOException covers FileLoadException and FileNotFoundException, and a file another process has locked;
            // InvalidOperationException is a .deps.json that cannot be read.
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                return new Loaded(context, null, $"{path} does not load: {ex.Message}");
            }
        }

        private static Result FindClass(Assembly assembly, string path, string handlerClass)
        {
            Type type;
            try
            {
                // Throwing, since without it a class whose base class is missing looks like one that is not there.
                type = assembly.GetType(handlerClass, throwOnError: true)!;
            }
            // Not a class name (empty, or with an assembly name after it), no such class, or one that breaks a type rule.
            catch (Exception ex) when (ex is ArgumentException or TypeLoadException)
            {
                return new Result(null, nameof(FilterOptions.HandlerClass),
                    $"{path} has no class \"{handlerClass}\" that loads; give the full name with its namespace, such as Acme.Handlers.UserHandler " +
                    $"(upper and lower case matter). {ex.Message}");
            }
            // The class's base or interfaces are in an assembly that is missing, or newer than the service's.
            catch (Exception ex) when (ex is BadImageFormatException or IOException)
            {
                return new Result(null, nameof(FilterOptions.HandlerClass), $"{handlerClass} in {path} does not load: {ex.Message}");
            }

            // Beryllium.API is always the service's (HandlerLoadContext refuses a newer one), so there is no other
            // IDirectoryChangeHandler a class could implement.
            return type is { IsClass: true, IsVisible: true, IsAbstract: false, ContainsGenericParameters: false }
                && typeof(IDirectoryChangeHandler).IsAssignableFrom(type)
                ? new Result(type)
                : new Result(null, nameof(FilterOptions.HandlerClass),
                    $"{handlerClass} in {path} is not a public, non-abstract class implementing {typeof(IDirectoryChangeHandler).FullName}.");
        }
    }
}