namespace Beryllium.Options
{
    /// <summary>Which settings differ from those the service started with and only a restart can apply.</summary>
    internal static class SettingsDifference
    {
        /// <summary>The properties of a filter that belong to the service; its other keys are its handler's.</summary>
        private static readonly HashSet<string> FilterSettings = new(
            typeof(FilterOptions).GetProperties().Select(static p => p.Name)
                .Except([nameof(FilterOptions.HandlerAssembly), nameof(FilterOptions.HandlerClass)]),
            StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The keys, sorted, never their values: some are passwords. Settings of a filter's handler are not among them,
        /// nor a filter's place in the list, since a resume finds the filters by name.
        /// </summary>
        public static IReadOnlyList<string> NeedingRestart(IConfiguration started, IConfiguration now)
        {
            Dictionary<string, string> filtersBefore = Filters(started);
            Dictionary<string, string> filtersNow = Filters(now);
            Dictionary<string, (string Key, string Value)> before = ServiceSettings(started, filtersNow);
            Dictionary<string, (string Key, string Value)> after = ServiceSettings(now, filtersNow);
            List<string> added = [.. filtersNow.Where(f => !filtersBefore.ContainsKey(f.Key)).Select(static f => f.Value)];

            IEnumerable<string> changed = before.Keys.Union(after.Keys, before.Comparer)
                .Where(id => before.GetValueOrDefault(id).Value != after.GetValueOrDefault(id).Value)
                .Select(id => after.TryGetValue(id, out (string Key, string Value) setting) ? setting.Key : before[id].Key)
                .Where(key => !added.Any(filter => key.StartsWith(filter + ":", StringComparison.OrdinalIgnoreCase)));
            return
            [
                .. changed.Concat(added.Select(filter => $"{filter} (new filter \"{now[filter + ":" + nameof(FilterOptions.Name)]}\")"))
                    .Order(StringComparer.OrdinalIgnoreCase),
            ];
        }

        /// <summary>The filters' names and sections (<c>Beryllium:Filters:0</c>).</summary>
        private static Dictionary<string, string> Filters(IConfiguration settings)
        {
            Dictionary<string, string> filters = new(StringComparer.OrdinalIgnoreCase);
            foreach (IConfigurationSection filter in settings.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Filters)}").GetChildren())
            {
                _ = filters.TryAdd(filter[nameof(FilterOptions.Name)] ?? filter.Path, filter.Path);
            }
            return filters;
        }

        /// <summary>
        /// The service's settings that have a value, under a name that does not depend on the filters' order. The key is the
        /// one to look for in the file now: a filter's is where <paramref name="filtersNow"/> has it.
        /// </summary>
        private static Dictionary<string, (string Key, string Value)> ServiceSettings(IConfiguration settings, Dictionary<string, string> filtersNow)
        {
            Dictionary<string, (string Key, string Value)> found = new(StringComparer.OrdinalIgnoreCase);
            string filterList = $"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Filters)}:";
            string encryption = $"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Encryption)}:"; // read only by --protect
            IEnumerable<KeyValuePair<string, string?>> all = settings.GetSection(BerylliumOptions.SectionName).AsEnumerable()
                .Concat(settings.GetSection(FileLoggingOptions.SectionPath).AsEnumerable());
            foreach ((string key, string? value) in all)
            {
                if (!string.IsNullOrEmpty(value) && !key.StartsWith(filterList, StringComparison.OrdinalIgnoreCase)
                    && !key.StartsWith(encryption, StringComparison.OrdinalIgnoreCase))
                {
                    found[key] = (key, value);
                }
            }

            foreach ((string name, string path) in Filters(settings))
            {
                foreach ((string key, string? value) in settings.GetSection(path).AsEnumerable(makePathsRelative: true))
                {
                    if (!string.IsNullOrEmpty(value) && FilterSettings.Contains(key.Split(':')[0]))
                    {
                        found[$"{filterList}{name}:{key}"] = ($"{filtersNow.GetValueOrDefault(name, path)}:{key}", value);
                    }
                }
            }
            return found;
        }
    }
}