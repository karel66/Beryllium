using System.Reflection;

using Beryllium.Handlers;

namespace Beryllium.Options
{
    /// <summary>
    /// Checks every Beryllium setting at startup. It fails when Host is missing, when there is no driver or a driver has
    /// no name or base DN, when driver names repeat or hold characters a file name cannot, when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
    /// not decrypt on this computer, when the WriterAccount is not an LDAP DN or has a password that does not decrypt, when
    /// a driver's handler assembly is missing or does not load, its handler class is missing, is no handler or (with <paramref name="services"/>)
    /// has no constructor the service can call, when a driver's base DN is not a DN its scope or change types are unknown, or its object classes or attributes can match nothing, when a PasswordAttributes or IgnoredAttributes name is blank or has spaces around it, when PendingEventsDirectory holds a character no path can, when the container of the ID policies is not a DN, or when the connection, Handlers, Pool or
    /// Metrics settings are out of range. With <paramref name="configuration"/>, it also refuses what is set there but binds to
    /// nothing, such as a misspelt key or a list given as one value (<see cref="UnboundSettings"/>), and drivers not numbered
    /// from 0 without gaps.
    /// <paramref name="loader"/> is the service's own, so the assemblies checked here are the ones the drivers then use.
    /// </summary>
    public sealed class SettingsValidator(HandlerAssemblyLoader? loader = null, IServiceProviderIsService? services = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : Microsoft.Extensions.Options.IValidateOptions<BerylliumOptions>
    {
        private readonly HandlerAssemblyLoader _loader = loader ?? new HandlerAssemblyLoader();

        public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, BerylliumOptions options)
        {
            List<string> problems =
            [
                .. DriverListProblems(options),
                .. options.ConnectionProblems(),
                .. configuration is null ? [] : UnboundSettings(configuration.GetSection(BerylliumOptions.SectionName), typeof(BerylliumOptions)),
                .. configuration is null ? [] : UnboundSettings(configuration.GetSection(FileLoggingOptions.SectionPath), typeof(FileLoggingOptions)),
                .. DriverKeys(),
                .. options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [],
                .. options.WriterAccount?.Problems($"{BerylliumOptions.SectionName}:WriterAccount", "writer account", passwordRequired: false) ?? [],
            ];
            problems.AddRange(options.Handlers.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Handlers: {p}"));
            problems.AddRange(options.Drivers.SelectMany((f, i) => f.Problems(i, this._loader, services, options.CanWriteBack, options.CanIssueIds)));
            problems.AddRange(options.IdPolicies.Problems().Select(static p => $"{BerylliumOptions.SectionName}:IdPolicies: {p}"));
            problems.AddRange(options.Metrics.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Metrics: {p}"));
            problems.AddRange(options.Pool.Problems().Select(static p => $"{BerylliumOptions.SectionName}:Pool: {p}"));
            if (options.PasswordAttributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a || BerylliumOptions.CanonicalAttribute(a).Length == 0))
            {
                problems.Add($"{BerylliumOptions.SectionName}:PasswordAttributes: names must not be blank or begin or end with spaces. " +
                    "Such a name matches no attribute, so the values of the one meant would be reported, logged and spooled.");
            }
            if (options.IgnoredAttributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a))
            {
                problems.Add($"{BerylliumOptions.SectionName}:IgnoredAttributes: names must not be blank or begin or end with spaces; such a name matches no attribute.");
            }
            if (options.PendingEventsDirectory?.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                problems.Add($"{BerylliumOptions.SectionName}:PendingEventsDirectory holds a character a path cannot (such as |).");
            }
            return problems.Count == 0
                ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
                : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems);
        }

        /// <summary>The host and the driver list as a whole: at least one driver, each named and with a base DN, names unique and usable in file names.</summary>
        private static IEnumerable<string> DriverListProblems(BerylliumOptions options)
        {
            if (string.IsNullOrWhiteSpace(options.Host))
            {
                yield return $"{BerylliumOptions.SectionName}:Host is required.";
            }
            if (options.Drivers.Count == 0)
            {
                yield return $"At least one entry in {BerylliumOptions.SectionName}:Drivers is required.";
            }
            if (!options.Drivers.All(static f => !string.IsNullOrWhiteSpace(f.Name) && !string.IsNullOrWhiteSpace(f.Filter.BaseDn)))
            {
                yield return $"Every entry in {BerylliumOptions.SectionName}:Drivers needs a Name and a Filter with a BaseDn.";
            }
            if (options.Drivers.Any(static f => !string.IsNullOrWhiteSpace(f.Name) && f.Name.Trim() != f.Name))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Drivers must not begin or end with spaces; they tag the log lines that go to the driver's trace file.";
            }
            if (options.Drivers.Select(static f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Drivers.Count)
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Drivers must be unique.";
            }
            if (!options.Drivers.All(static f => f.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Drivers must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they appear in logs, metrics and the --pending listing.";
            }
        }

        /// <summary>
        /// Drivers not numbered 0, 1, 2 and so on, as an environment variable can name them (<c>Beryllium__Drivers__5__Name</c>).
        /// They bind by position, so the trace file and the handler's own settings would be looked for under another number.
        /// </summary>
        private IEnumerable<string> DriverKeys()
        {
            string[] keys = [.. configuration?.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Drivers)}").GetChildren().Select(static f => f.Key) ?? []];
            if (keys.Select(static (key, i) => key == i.ToString(System.Globalization.CultureInfo.InvariantCulture)).All(static inPlace => inPlace))
            {
                return [];
            }
            return [$"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Drivers)} has the keys {string.Join(", ", keys)}; drivers are numbered 0, 1, 2 and so on, without gaps."];
        }

        /// <summary>
        /// What is set in <paramref name="section"/> but binds to nothing in <paramref name="type"/>, and in the sections below
        /// it: a key that is no property of it, a section or list given as one value (<c>"WriterAccount": "cn=a1,o=sys"</c>,
        /// <c>"ObjectClass": "inetOrgPerson"</c>), and one value given as a list or section. Without a word, an account would be unset, a driver would report every class,
        /// or a default be used; a list in place of one value in a driver leaves the whole driver out. A driver's other keys are its handler's, unless they belong in its Filter section.
        /// </summary>
        private static IEnumerable<string> UnboundSettings(IConfigurationSection section, Type type)
        {
            PropertyInfo[] settings = SettingsOf(type);
            string names = string.Join(", ", settings.Select(static s => s.Name));
            if (!string.IsNullOrEmpty(section.Value))
            {
                yield return $"{section.Path} is a value; it is a section with {names}.";
                yield break;
            }
            foreach (IConfigurationSection child in section.GetChildren())
            {
                if (Array.Find(settings, s => IsNamed(s, child.Key)) is { } setting)
                {
                    foreach (string problem in UnboundIn(child, setting.PropertyType))
                    {
                        yield return problem;
                    }
                }
                else if (type != typeof(DriverOptions))
                {
                    yield return $"{child.Path} is not a setting; the section has only {names}.";
                }
                else if (Array.Exists(SettingsOf(typeof(FilterOptions)), s => IsNamed(s, child.Key)))
                {
                    yield return $"{child.Path} belongs in the driver's {nameof(DriverOptions.Filter)} section: {section.Path}:{nameof(DriverOptions.Filter)}:{child.Key}.";
                }
            }
        }

        /// <summary>The same for one setting: a list, a section or a single value.</summary>
        private static IEnumerable<string> UnboundIn(IConfigurationSection setting, Type type)
        {
            Type? element = type.IsArray ? type.GetElementType() : type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>) ? type.GetGenericArguments()[0] : null;
            if (element is not null && !string.IsNullOrEmpty(setting.Value))
            {
                return [IsSection(element) ? $"{setting.Path} is a value; it is a list of sections." : $"{setting.Path} is a value; it is a list, e.g. [ \"{setting.Value}\" ]."];
            }
            if (element is not null)
            {
                return setting.GetChildren().SelectMany(item => UnboundIn(item, element));
            }
            if (IsSection(type))
            {
                return UnboundSettings(setting, type);
            }
            return setting.GetChildren().Any() ? [$"{setting.Path} is a list or a section; it is one value."] : [];
        }

        /// <summary>The class is one of the options classes, whose properties are the settings of a section.</summary>
        private static bool IsSection(Type type) => type.IsClass && type.Namespace == typeof(BerylliumOptions).Namespace;

        /// <summary>The properties the configuration sets; the others are worked out from them.</summary>
        private static PropertyInfo[] SettingsOf(Type type) => [.. type.GetProperties().Where(static p => p.SetMethod is { IsPublic: true })];

        private static bool IsNamed(PropertyInfo setting, string key) => string.Equals(setting.Name, key, StringComparison.OrdinalIgnoreCase);
    }
}