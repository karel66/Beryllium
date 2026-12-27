using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Beryllium.Tests
{
    /// <summary>Reading the settings again while the service runs, and which changes have to wait for a restart.</summary>
    public sealed class SettingsSourceTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "beryllium-reread-" + Guid.NewGuid().ToString("N"));

        public SettingsSourceTests()
        {
            Directory.CreateDirectory(Path.Combine(this._root, "Beryllium"));
            Directory.CreateDirectory(Path.Combine(this._root, "config"));
            WriteServerFile("""{ "Beryllium": { "Port": 1636, "Host": "file" } }""");
        }

        private string ServerFile => Path.Combine(this._root, "config", "appsettings.json");

        public void Dispose() => Directory.Delete(this._root, recursive: true);

        private void WriteServerFile(string json) => File.WriteAllText(this.ServerFile, json);

        private IHost Build(Action<IConfigurationBuilder>? configure = null)
        {
            Startup? startup = null;
            string folder = Path.Combine(this._root, "Beryllium");
            IHost host = Program.CreateHostBuilder(
                ["--contentRoot=" + folder, "--environment=Production", "--FileLogging:Directory=" + Path.Combine(this._root, "logs"), "--Beryllium:Host=command"],
                folder, s => startup = s).ConfigureAppConfiguration(c => configure?.Invoke(c)).Build();
            startup!.Logger!.Dispose();
            return host;
        }

        [Fact]
        public void Settings_read_again_have_the_files_new_values_and_the_same_command_line()
        {
            using IHost host = Build();
            WriteServerFile("""{ "Beryllium": { "Port": 2636, "Host": "changed" } }""");

            IConfigurationRoot now = host.Services.GetRequiredService<SettingsSource>().Read();

            Assert.Equal("2636", now["Beryllium:Port"]);
            Assert.Equal("command", now["Beryllium:Host"]);
            Assert.Equal("1636", host.Services.GetRequiredService<IConfiguration>()["Beryllium:Port"]);
        }

        [Fact]
        public void A_settings_file_that_is_not_JSON_is_named()
        {
            using IHost host = Build();
            WriteServerFile("{ \"Beryllium\": ");

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<SettingsSource>().Read());

            Assert.Contains(this.ServerFile, ex.Message);
        }

        [Fact]
        public void A_settings_file_another_program_has_locked_is_an_error_not_a_crash()
        {
            using IHost host = Build();
            using FileStream locked = new(this.ServerFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            _ = Assert.Throws<InvalidOperationException>(() => host.Services.GetRequiredService<SettingsSource>().Read());
        }

        [Fact]
        public void No_settings_file_is_watched()
        {
            // A change would run the settings check in the background, which loads, and so locks, the handler assemblies.
            List<FileConfigurationSource> files = [];
            using IHost host = Build(c => files.AddRange(c.Sources.OfType<FileConfigurationSource>()));

            Assert.True(files.Count >= 3); // appsettings.json, appsettings.Production.json and the server file
            Assert.DoesNotContain(files, static f => f.ReloadOnChange);
        }

        private static IReadOnlyList<string> Compare(string key, string value)
        {
            Dictionary<string, string?> settings = Started();
            settings[key] = value;
            return SettingsDifference.NeedingRestart(From(Started()), From(settings));
        }

        private static IConfiguration From(Dictionary<string, string?> settings) => new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        private static Dictionary<string, string?> Started() => new()
        {
            ["Beryllium:Host"] = "ldap",
            ["Beryllium:WriterAccount:Password"] = "old",
            ["FileLogging:Directory"] = "logs",
            ["Beryllium:Drivers:0:Name"] = "users",
            ["Beryllium:Drivers:0:Filter:BaseDn"] = "ou=users,o=x",
            ["Beryllium:Drivers:0:Filter:ObjectClass:0"] = "inetOrgPerson",
            ["Beryllium:Drivers:0:HandlerAssembly"] = "C:\\a.dll",
            ["Beryllium:Drivers:0:HandlerClass"] = "A",
            ["Beryllium:Drivers:0:Target"] = "one",
            ["Beryllium:Drivers:1:Name"] = "groups",
            ["Beryllium:Drivers:1:Filter:BaseDn"] = "ou=groups,o=x",
        };

        [Theory]
        [InlineData("Beryllium:Drivers:0:HandlerAssembly")]
        [InlineData("Beryllium:Drivers:0:HandlerClass")]
        [InlineData("Beryllium:Drivers:0:Target")]
        [InlineData("Beryllium:Drivers:0:Mapping:mail")]
        [InlineData("Beryllium:Drivers:0:Rest:Target")]
        [InlineData("Acme:Url")]
        [InlineData("Beryllium:Encryption:Certificates:0")] // only --protect reads it
        public void Handler_settings_need_no_restart(string key) => Assert.Empty(Compare(key, "new"));

        [Theory]
        [InlineData("Beryllium:Host")]
        [InlineData("Beryllium:WriterAccount:Password")]
        [InlineData("Beryllium:Handlers:MaxRetryDelaySeconds")]
        [InlineData("FileLogging:Directory")]
        [InlineData("Beryllium:Drivers:0:Filter:BaseDn")]
        [InlineData("Beryllium:Drivers:0:Filter:ObjectClass:0")]
        [InlineData("Beryllium:Drivers:1:Workers")]
        public void Other_changed_settings_are_named_without_their_values(string key) => Assert.Equal([key], Compare(key, "77"));

        [Fact]
        public void A_setting_left_out_now_is_named()
        {
            Dictionary<string, string?> settings = Started();
            _ = settings.Remove("Beryllium:Host");

            Assert.Equal(["Beryllium:Host"], SettingsDifference.NeedingRestart(From(Started()), From(settings)));
        }

        [Fact]
        public void Reordered_drivers_are_no_difference()
        {
            Dictionary<string, string?> reordered = Started().ToDictionary(
                static s => s.Key.Replace("Drivers:0", "Drivers:x").Replace("Drivers:1", "Drivers:0").Replace("Drivers:x", "Drivers:1"), static s => s.Value);

            Assert.Empty(SettingsDifference.NeedingRestart(From(Started()), From(reordered)));
        }

        [Fact]
        public void A_setting_a_moved_driver_lost_is_named_where_the_driver_is_now()
        {
            Dictionary<string, string?> settings = Started().ToDictionary(
                static s => s.Key.Replace("Drivers:1", "Drivers:2").Replace("Drivers:0", "Drivers:1"), static s => s.Value);
            _ = settings.Remove("Beryllium:Drivers:1:Filter:ObjectClass:0");
            settings["Beryllium:Drivers:0:Name"] = "audit";
            settings["Beryllium:Drivers:0:Filter:BaseDn"] = "ou=audit,o=x";

            Assert.Equal(["Beryllium:Drivers:0 (new driver \"audit\")", "Beryllium:Drivers:1:Filter:ObjectClass:0"],
                SettingsDifference.NeedingRestart(From(Started()), From(settings)));
        }

        [Fact]
        public void An_added_driver_is_named()
        {
            Dictionary<string, string?> settings = Started();
            settings["Beryllium:Drivers:2:Name"] = "devices";
            settings["Beryllium:Drivers:2:Filter:BaseDn"] = "ou=devices,o=x";

            Assert.Equal(["Beryllium:Drivers:2 (new driver \"devices\")"], SettingsDifference.NeedingRestart(From(Started()), From(settings)));
        }
    }
}