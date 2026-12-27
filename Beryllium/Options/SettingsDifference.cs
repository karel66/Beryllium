namespace Beryllium.Options
{
    /// <summary>Which settings differ from those the service started with and only a restart can apply.</summary>
    internal static class SettingsDifference
    {
        /// <summary>The properties of a driver that belong to the service; the rest, and its other keys, are its handler's, which a resume makes anew.</summary>
        private static readonly HashSet<string> DriverSettings = new(
            typeof(DriverOptions).GetProperties().Select(static p => p.Name)
                .Except([nameof(DriverOptions.HandlerAssembly), nameof(DriverOptions.HandlerClass), nameof(DriverOptions.Rest)]),
            StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The keys, sorted, never their values: some are passwords. Settings of a driver's handler are not among them,
        /// nor a driver's place in the list, since a resume finds the drivers by name.
        /// </summary>
        public static IReadOnlyList<string> NeedingRestart(IConfiguration started, IConfiguration now)
        {
            Dictionary<string, string> driversBefore = Drivers(started);
            Dictionary<string, string> driversNow = Drivers(now);
            Dictionary<string, (string Key, string Value)> before = ServiceSettings(started, driversNow);
            Dictionary<string, (string Key, string Value)> after = ServiceSettings(now, driversNow);
            List<string> added = [.. driversNow.Where(f => !driversBefore.ContainsKey(f.Key)).Select(static f => f.Value)];

            IEnumerable<string> changed = before.Keys.Union(after.Keys, before.Comparer)
                .Where(id => before.GetValueOrDefault(id).Value != after.GetValueOrDefault(id).Value)
                .Select(id => after.TryGetValue(id, out (string Key, string Value) setting) ? setting.Key : before[id].Key)
                .Where(key => !added.Any(driver => key.StartsWith(driver + ":", StringComparison.OrdinalIgnoreCase)));
            return
            [
                .. changed.Concat(added.Select(driver => $"{driver} (new driver \"{now[driver + ":" + nameof(DriverOptions.Name)]}\")"))
                    .Order(StringComparer.OrdinalIgnoreCase),
            ];
        }

        /// <summary>The drivers' names and sections (<c>Beryllium:Drivers:0</c>).</summary>
        private static Dictionary<string, string> Drivers(IConfiguration settings)
        {
            Dictionary<string, string> drivers = new(StringComparer.OrdinalIgnoreCase);
            foreach (IConfigurationSection driver in settings.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Drivers)}").GetChildren())
            {
                _ = drivers.TryAdd(driver[nameof(DriverOptions.Name)] ?? driver.Path, driver.Path);
            }
            return drivers;
        }

        /// <summary>
        /// The service's settings that have a value, under a name that does not depend on the drivers' order. The key is the
        /// one to look for in the file now: a driver's is where <paramref name="driversNow"/> has it.
        /// </summary>
        private static Dictionary<string, (string Key, string Value)> ServiceSettings(IConfiguration settings, Dictionary<string, string> driversNow)
        {
            Dictionary<string, (string Key, string Value)> found = new(StringComparer.OrdinalIgnoreCase);
            string driverList = $"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Drivers)}:";
            string encryption = $"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Encryption)}:"; // read only by --protect
            IEnumerable<KeyValuePair<string, string?>> all = settings.GetSection(BerylliumOptions.SectionName).AsEnumerable()
                .Concat(settings.GetSection(FileLoggingOptions.SectionPath).AsEnumerable());
            foreach ((string key, string? value) in all)
            {
                if (!string.IsNullOrEmpty(value) && !key.StartsWith(driverList, StringComparison.OrdinalIgnoreCase)
                    && !key.StartsWith(encryption, StringComparison.OrdinalIgnoreCase))
                {
                    found[key] = (key, value);
                }
            }

            foreach ((string name, string path) in Drivers(settings))
            {
                foreach ((string key, string? value) in settings.GetSection(path).AsEnumerable(makePathsRelative: true))
                {
                    if (!string.IsNullOrEmpty(value) && DriverSettings.Contains(key.Split(':')[0]))
                    {
                        found[$"{driverList}{name}:{key}"] = ($"{driversNow.GetValueOrDefault(name, path)}:{key}", value);
                    }
                }
            }
            return found;
        }
    }
}