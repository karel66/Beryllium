using Beryllium.Handlers;

namespace Beryllium.Options
{
    /// <summary>
    /// Checks every Beryllium setting at startup. It fails when Host is missing, when there is no filter or a filter has
    /// no name or base DN, when filter names repeat or hold characters a file name cannot, when the monitor's credentials are half configured, its user is not an LDAP DN or its password does
    /// not decrypt on this computer, when the WriterAccount is not an LDAP DN or has a password that does not decrypt, when
    /// a filter's handler assembly is missing, does not load, has no single handler class or (with <paramref name="services"/>)
    /// no constructor the service can call, when a filter's base DN is not a DN, when a PasswordAttributes name is blank or has spaces around it, or when the connection, Handlers, Pool or
    /// Metrics settings are out of range. With <paramref name="configuration"/>, it also refuses keys in the Credentials and
    /// WriterAccount sections other than User and Password: a misspelt key binds nothing, so the account would quietly be
    /// anonymous, or the writer account would lose its password (no write-back) or its DN (no loopback prevention).
    /// <paramref name="loader"/> is the service's own, so the assemblies checked here are the ones the filters then use.
    /// </summary>
    public sealed class SettingsValidator(HandlerAssemblyLoader? loader = null, IServiceProviderIsService? services = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null) : Microsoft.Extensions.Options.IValidateOptions<BerylliumOptions>
    {
        private static readonly string[] AccountKeys = [nameof(Credentials.User), nameof(Credentials.Password)];

        private readonly HandlerAssemblyLoader _loader = loader ?? new HandlerAssemblyLoader();

        public Microsoft.Extensions.Options.ValidateOptionsResult Validate(string? name, BerylliumOptions options)
        {
            List<string> problems =
            [
                .. FilterListProblems(options),
                .. options.ConnectionProblems(),
                .. UnknownAccountKeys(nameof(BerylliumOptions.Credentials)),
                .. UnknownAccountKeys(nameof(BerylliumOptions.WriterAccount)),
                .. options.Credentials?.Problems($"{BerylliumOptions.SectionName}:Credentials", "monitor account") ?? [],
                .. options.WriterAccount?.Problems($"{BerylliumOptions.SectionName}:WriterAccount", "writer account", passwordRequired: false) ?? [],
            ];
            if (options.Handlers.Problem() is { } handlers)
            {
                problems.Add($"{BerylliumOptions.SectionName}:Handlers: {handlers}");
            }
            problems.AddRange(options.Filters.SelectMany((f, i) => f.Problems(i, this._loader, options.Handlers.Path, services, options.CanWriteBack)));
            if (options.Metrics.Problem() is { } metrics)
            {
                problems.Add($"{BerylliumOptions.SectionName}:Metrics: {metrics}");
            }
            if (options.Pool.Problem() is { } pool)
            {
                problems.Add($"{BerylliumOptions.SectionName}:Pool: {pool}");
            }
            if (options.PasswordAttributes.Any(static a => string.IsNullOrWhiteSpace(a) || a.Trim() != a || BerylliumOptions.CanonicalAttribute(a).Length == 0))
            {
                problems.Add($"{BerylliumOptions.SectionName}:PasswordAttributes: names must not be blank or begin or end with spaces. " +
                    "Such a name matches no attribute, so the values of the one meant would be reported, logged and spooled.");
            }
            if (options.FilterCheckWorkers is < 1 or > MonitoredSearch.MaxWorkers)
            {
                problems.Add($"{BerylliumOptions.SectionName}:FilterCheckWorkers: {options.FilterCheckWorkers} is not between 1 and {MonitoredSearch.MaxWorkers}.");
            }
            return problems.Count == 0
                ? Microsoft.Extensions.Options.ValidateOptionsResult.Success
                : Microsoft.Extensions.Options.ValidateOptionsResult.Fail(problems);
        }

        /// <summary>The host and the filter list as a whole: at least one filter, each named and with a base DN, names unique and usable in file names.</summary>
        private static IEnumerable<string> FilterListProblems(BerylliumOptions options)
        {
            if (string.IsNullOrWhiteSpace(options.Host))
            {
                yield return $"{BerylliumOptions.SectionName}:Host is required.";
            }
            if (options.Filters.Count == 0)
            {
                yield return $"At least one entry in {BerylliumOptions.SectionName}:Filters is required.";
            }
            if (!options.Filters.All(static s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.BaseDn)))
            {
                yield return $"Every entry in {BerylliumOptions.SectionName}:Filters needs a Name and BaseDn.";
            }
            if (options.Filters.Any(static s => !string.IsNullOrWhiteSpace(s.Name) && s.Name.Trim() != s.Name))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must not begin or end with spaces; they tag the log lines that go to the filter's trace file.";
            }
            if (options.Filters.Select(static s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Filters.Count)
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must be unique.";
            }
            if (!options.Filters.All(static s => s.Name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0))
            {
                yield return $"Names in {BerylliumOptions.SectionName}:Filters must not contain characters a file name cannot hold (\\ / : * ? \" < > |); they appear in logs, metrics and the --pending listing.";
            }
        }

        /// <summary>
        /// Keys of an account section other than User and Password, and an account given as one value instead of a
        /// section (<c>"WriterAccount": "cn=a1,o=sys"</c>): both bind to nothing, so the account would quietly be unset.
        /// </summary>
        private IEnumerable<string> UnknownAccountKeys(string account)
        {
            return configuration?.GetSection($"{BerylliumOptions.SectionName}:{account}") is not { } section
                ? []
                : string.IsNullOrEmpty(section.Value)
                ? section.GetChildren()
                    .Where(c => !AccountKeys.Contains(c.Key, StringComparer.OrdinalIgnoreCase))
                    .Select(c => $"{c.Path} is not a setting; an account has only User and Password.")
                : [$"{section.Path} is a value; an account is a section with User and Password."];
        }
    }
}