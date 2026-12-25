using System.Reflection;

using Beryllium.API;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Picks the constructor of a handler class the service calls, and calls it. The settings validation picks it the same
    /// way, so a class whose constructor asks for something the service does not have stops the service at startup,
    /// naming the filter, rather than when the monitor starts.
    /// <para>
    /// A constructor can be called when the service can give each of its parameters: the filter's section
    /// (<c>IConfigurationSection</c>), one of the services a handler may take (<see cref="IsForHandlers"/>), or the
    /// parameter's default value. One whose parameter types do not load is passed over. Of those, the one with the
    /// most parameters is used, or the one marked <see cref="ActivatorUtilitiesConstructorAttribute"/>. ActivatorUtilities
    /// itself is not used: given the section, it insists on a constructor that takes it, so a class with a second
    /// constructor for its tests (<c>(IConfigurationSection, FakeDependency)</c>) could not be created at all.
    /// </para>
    /// </summary>
    internal static class HandlerConstructor
    {
        /// <summary>
        /// Why no constructor of <paramref name="type"/> can be called with <paramref name="services"/>, or null. With
        /// <paramref name="canRead"/> false (no WriterAccount password), a constructor that takes
        /// <see cref="IDirectoryReader"/> is refused too, even with a default value: every read would fail, so the
        /// service stops at startup rather than dropping or holding up changes later. The same goes for
        /// <see cref="IIdGenerator"/> with <paramref name="canIssueIds"/> false (no password, or no container of policies).
        /// </summary>
        public static string? Problem(Type type, IServiceProviderIsService services, bool canRead = true, bool canIssueIds = true)
        {
            ConstructorInfo? constructor = Choose(type, services, out string? problem);
            if (constructor is null)
            {
                return problem;
            }
            if (!canRead && Takes(constructor, typeof(IDirectoryReader)))
            {
                return $"{type.FullName} takes IDirectoryReader, which reads as {Options.BerylliumOptions.SectionName}:WriterAccount; " +
                    "set the WriterAccount's User and Password.";
            }
            if (!canIssueIds && Takes(constructor, typeof(IIdGenerator)))
            {
                return $"{type.FullName} takes IIdGenerator, which updates the policies under {Options.BerylliumOptions.SectionName}:IdPolicies:ContainerDn " +
                    $"as {Options.BerylliumOptions.SectionName}:WriterAccount; set the ContainerDn and the WriterAccount's User and Password.";
            }
            return null;
        }

        private static bool Takes(ConstructorInfo constructor, Type service) => constructor.GetParameters().Any(p => p.ParameterType == service);

        /// <summary>
        /// A new <paramref name="type"/>, its constructor given <paramref name="configuration"/> (as IConfiguration),
        /// <paramref name="section"/> and services.
        /// </summary>
        /// <exception cref="InvalidOperationException">No constructor can be called (see <see cref="Problem"/>).</exception>
        public static IDirectoryChangeHandler Create(Type type, IServiceProvider services, IConfiguration configuration, IConfigurationSection section)
        {
            ConstructorInfo constructor = Choose(type, services.GetRequiredService<IServiceProviderIsService>(), out string? problem)
                ?? throw new InvalidOperationException(problem);
            object?[] arguments = [.. constructor.GetParameters().Select(p => Argument(p, services, configuration, section))];
            // Unwrapped, so a constructor's own exception is what the caller sees, not a TargetInvocationException.
            return (IDirectoryChangeHandler)constructor.Invoke(BindingFlags.DoNotWrapExceptions, null, arguments, null);
        }

        private static ConstructorInfo? Choose(Type type, IServiceProviderIsService services, out string? problem)
        {
            ConstructorInfo[] all;
            try
            {
                all = type.GetConstructors();
            }
            catch (Exception ex) when (IsLoadError(ex))
            {
                problem = $"the constructors of {type.FullName} cannot be read: {ex.Message}";
                return null;
            }
            ConstructorInfo[] marked = [.. all.Where(IsMarked)];
            ConstructorInfo[] candidates = marked.Length > 0 ? marked : all;
            // Reading a constructor's parameters loads their types: a test constructor may name an assembly that is not
            // deployed, or the handler may be built against a newer Microsoft.Extensions.* than the service has.
            List<ConstructorInfo> readable = [];
            string? loadError = null;
            foreach (ConstructorInfo candidate in candidates)
            {
                try
                {
                    _ = candidate.GetParameters();
                    readable.Add(candidate);
                }
                catch (Exception ex) when (IsLoadError(ex))
                {
                    loadError ??= ex.Message;
                }
            }
            ConstructorInfo[] usable = [.. readable
                .Where(c => c.GetParameters().All(p => CanGive(p, services)))
                .OrderByDescending(static c => c.GetParameters().Length)];
            if (usable.Length == 0)
            {
                if (readable.Count == 0 && loadError is not null)
                {
                    problem = $"no constructor of {type.FullName} can be called: a parameter's type does not load. {loadError}";
                    return null;
                }
                IEnumerable<string> missing = readable
                    .SelectMany(c => c.GetParameters().Where(p => !CanGive(p, services)))
                    .Select(static p => p.ParameterType.FullName ?? p.ParameterType.Name)
                    .Distinct();
                problem = candidates.Length == 0
                    ? $"{type.FullName} has no public constructor."
                    : $"no constructor of {type.FullName} can be called: the service has no {string.Join(", ", missing)}. A handler's " +
                        "constructor may take IConfigurationSection (the filter's settings), ILogger<T>, ILoggerFactory, TimeProvider, IConfiguration, IDirectoryReader and IIdGenerator.";
                return null;
            }
            if (usable.Length > 1 && usable[1].GetParameters().Length == usable[0].GetParameters().Length)
            {
                problem = $"{type.FullName} has more than one constructor with {usable[0].GetParameters().Length} parameter(s) the " +
                    "service can call; mark the one to use with [ActivatorUtilitiesConstructor].";
                return null;
            }
            problem = null;
            return usable[0];
        }

        /// <summary>
        /// Whether the constructor is marked as the one to use. Looking for the mark loads the types of its other attributes;
        /// when one is not deployed the constructor counts as not marked, as it can be called all the same.
        /// </summary>
        private static bool IsMarked(ConstructorInfo constructor)
        {
            try
            {
                return constructor.IsDefined(typeof(ActivatorUtilitiesConstructorAttribute), false);
            }
            catch (Exception ex) when (IsLoadError(ex))
            {
                return false;
            }
        }

        private static bool CanGive(ParameterInfo parameter, IServiceProviderIsService services) =>
            parameter.ParameterType == typeof(IConfigurationSection)
            || (IsForHandlers(parameter.ParameterType) && services.IsService(parameter.ParameterType))
            || parameter.HasDefaultValue;

        /// <summary>
        /// The services a handler may take. Not whatever else the host has registered: its own parts are no contract, and
        /// some (IOptionsSnapshot&lt;T&gt;) count as registered but cannot be resolved outside a scope.
        /// </summary>
        private static bool IsForHandlers(Type type) =>
            type == typeof(IConfiguration) || type == typeof(TimeProvider) || type == typeof(IDirectoryReader) || type == typeof(IIdGenerator)
            || type == typeof(ILoggerFactory) || IsLogger(type);

        private static bool IsLogger(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ILogger<>);

        private static bool IsLoadError(Exception ex) => ex is IOException or TypeLoadException or BadImageFormatException;

        private static object? Argument(ParameterInfo parameter, IServiceProvider services, IConfiguration configuration, IConfigurationSection section)
        {
            Type type = parameter.ParameterType;
            if (type == typeof(IConfigurationSection))
            {
                return section;
            }
            if (type == typeof(IConfiguration))
            {
                return configuration;
            }
            if (IsLogger(type) && services.GetService<ILoggerFactory>() is { } loggers)
            {
                // Not the container's: it keeps every logger it makes, and with an ILogger<T> of a handler's class the
                // handler's assembly, which then could not be unloaded.
                return Activator.CreateInstance(typeof(Logger<>).MakeGenericType(type.GetGenericArguments()), loggers);
            }
            return (IsForHandlers(type) ? services.GetService(type) : null) ?? (parameter.HasDefaultValue ? parameter.DefaultValue : null);
        }
    }
}