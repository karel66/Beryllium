using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;

using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// The load context of one handler assembly. Beryllium.API and the Microsoft.Extensions.* libraries the service has
    /// are always the service's, so the handler interface and the types passed to a handler's constructor
    /// (<c>ILogger&lt;T&gt;</c>, <c>IConfiguration</c>) are the service's. Everything else comes from the handler's folder,
    /// as its .deps.json (or, without one, the folder) says, even when the service has its own copy, so a handler keeps the
    /// versions it was built and tested with. What the handler does not bring (the framework) is the service's.
    /// It can be unloaded, so that the files can be replaced while the service runs, unless the handler brings a mixed
    /// (C++/CLI) library: .NET refuses to load one into a context that can be unloaded.
    /// </summary>
    internal sealed class HandlerLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        private HandlerLoadContext(string path, string? mixedLibrary) : base(Path.GetFileNameWithoutExtension(path), isCollectible: mixedLibrary is null)
        {
            this._resolver = new AssemblyDependencyResolver(path);
            this.MixedLibrary = mixedLibrary;
        }

        /// <summary>The name of the mixed library because of which this context cannot be unloaded, or null.</summary>
        public string? MixedLibrary { get; }

        /// <summary>A context for the handler assembly <paramref name="path"/>, not loaded yet.</summary>
        public static HandlerLoadContext For(string path)
        {
            string folder = Path.GetDirectoryName(path)!;
            string runtimes = Path.Combine(folder, "runtimes"); // where a package's libraries for one platform go
            IEnumerable<string> files = Directory.EnumerateFiles(folder, "*.dll");
            if (Directory.Exists(runtimes))
            {
                files = files.Concat(Directory.EnumerateFiles(runtimes, "*.dll", SearchOption.AllDirectories));
            }
            return new HandlerLoadContext(path, Path.GetFileName(files.FirstOrDefault(IsMixed)));
        }

        /// <summary>
        /// Whether the file holds both .NET and native code of its own. One compiled ahead of time (ReadyToRun) is not marked
        /// as IL only either, but has a header for its native code, and can be unloaded.
        /// </summary>
        private static bool IsMixed(string file)
        {
            try
            {
                using FileStream stream = new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using PEReader reader = new(stream);
                return reader.PEHeaders.CorHeader is { } header && (header.Flags & CorFlags.ILOnly) == 0 && header.ManagedNativeHeaderDirectory.Size == 0;
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or UnauthorizedAccessException)
            {
                return false; // not a library, or one that does not load anyway
            }
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (Shared(assemblyName) is { } shared)
            {
                return shared;
            }

            string? file = this._resolver.ResolveAssemblyToPath(assemblyName);
            // Null leaves it to the default context: the framework, or a library the handler lacks.
            return file is null ? null : LoadFromAssemblyPath(file);
        }

        /// <summary>
        /// The service's copy of a shared library, or null when the library is not shared or the service does not have it.
        /// Its version must be at least the one the handler was built against: a handler's own newer copy would be a second
        /// copy with types of the same names that are not the service's, so a filter's handler would not match the
        /// interface or the constructor arguments. Such a handler does not load, and the startup check names the library.
        /// </summary>
        private static Assembly? Shared(AssemblyName requested)
        {
            if (requested.Name is not { } name
                || !(name.Equals(typeof(IDirectoryChangeHandler).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("Microsoft.Extensions.", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            Assembly service;
            try
            {
                service = Default.LoadFromAssemblyName(new AssemblyName(name));
            }
            catch (FileNotFoundException)
            {
                return null; // A Microsoft.Extensions library the service does not use: the handler's own.
            }

            Version? has = service.GetName().Version;
            return requested.Version is null || (has is not null && has >= requested.Version)
                ? service
                : throw new FileLoadException($"The handler was built against {name} {requested.Version}, but the service has {has}; build it against {has} or older.");
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string? file = this._resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return file is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(file);
        }
    }
}