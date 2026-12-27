using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Beryllium.Tests
{
    /// <summary>The server settings file ..\config\appsettings.json, outside the deployment folder.</summary>
    public sealed class ServerSettingsTests : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "beryllium-server-" + Guid.NewGuid().ToString("N"));
        private string AppFolder => Path.Combine(this._root, "Beryllium");

        public ServerSettingsTests()
        {
            Directory.CreateDirectory(this.AppFolder);
            File.WriteAllText(Path.Combine(this.AppFolder, "appsettings.json"), """
            { "Beryllium": { "Host": "shipped", "Credentials": { "User": "cn=shipped,o=sys" }, "Port": 636 } }
            """);
        }

        [Fact]
        public void The_commands_say_where_the_file_is_wrong_but_not_what_is_in_it()
        {
            string file = Path.Combine(this._root, "config", "appsettings.json");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "{ \"Beryllium\": {\n \"Password\": tSecret1 } }");

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => Program.LoadServiceConfiguration(this.AppFolder));

            Assert.Contains(file, ex.Message);
            Assert.Contains("line 2", ex.Message);
            Assert.DoesNotContain("Secret1", ex.Message);
        }

        [Fact]
        public void The_commands_do_not_crash_on_a_file_that_cannot_be_opened()
        {
            string file = Path.Combine(this._root, "config", "appsettings.json");
            _ = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using FileStream locked = new(file, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => Program.LoadServiceConfiguration(this.AppFolder));

            Assert.Contains(file, ex.Message);
        }

        public void Dispose()
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, recursive: true);
            }
        }

        private IHost Build(params string[] args)
        {
            Startup? startup = null;
            IHost host = Program.CreateHostBuilder(
                ["--contentRoot=" + this.AppFolder, "--environment=Production", "--FileLogging:Directory=" + Path.Combine(this._root, "logs"), .. args],
                this.AppFolder, s => startup = s).Build();
            startup!.Logger!.Dispose();
            return host;
        }

        [Fact]
        public void The_server_file_is_one_folder_up_in_config() =>
            Assert.Equal(Path.Combine(this._root, "config", "appsettings.json"), Program.ServerSettingsPath(this.AppFolder));

        [Fact]
        public void The_server_file_overrides_appsettings_and_the_command_line_overrides_both()
        {
            Directory.CreateDirectory(Path.Combine(this._root, "config"));
            File.WriteAllText(Path.Combine(this._root, "config", "appsettings.json"), """
            { "Beryllium": { "Host": "server", "Port": 1636 } }
            """);

            using IHost host = Build("--Beryllium:Port=2636");
            IConfiguration config = host.Services.GetRequiredService<IConfiguration>();

            Assert.Equal("server", config["Beryllium:Host"]);              // server file over appsettings.json
            Assert.Equal("cn=shipped,o=sys", config["Beryllium:Credentials:User"]);  // kept from appsettings.json
            Assert.Equal("2636", config["Beryllium:Port"]);                // command line over the server file
        }

        [Fact]
        public void Without_a_server_file_appsettings_is_used()
        {
            using IHost host = Build();
            Assert.Equal("shipped", host.Services.GetRequiredService<IConfiguration>()["Beryllium:Host"]);
        }

        [Fact]
        public void Shipped_appsettings_have_safe_production_defaults()
        {
            IConfigurationRoot config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false)
                .Build();
            BerylliumOptions options = new();
            config.GetSection(Beryllium.Options.BerylliumOptions.SectionName).Bind(options);

            Assert.False(options.IgnoreCertificateErrors);
            Assert.Empty(options.Host);
            Assert.Null(options.Credentials?.Dn);
            Assert.True(string.IsNullOrEmpty(options.Credentials?.Password));
            Assert.True(new Beryllium.Options.SettingsValidator().Validate(null, options).Failed);
        }

        [Fact]
        public void A_server_file_with_one_filter_gives_exactly_that_filter_over_the_shipped_settings()
        {
            // Lists merge by position, so anything in a shipped list would stay behind the server's items.
            File.Copy(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), Path.Combine(this.AppFolder, "appsettings.json"), overwrite: true);
            Directory.CreateDirectory(Path.Combine(this._root, "config"));
            File.WriteAllText(Path.Combine(this._root, "config", "appsettings.json"), $$"""
            { "Beryllium": { "Host": "server", "EventTypes": [ "AddValue" ], "PasswordAttributes": [ "userPassword" ], "IgnoredAttributes": [ "loginTime" ],
              "Drivers": [ { "Name": "passwords", "Filter": { "BaseDn": "o=org" }, "ChangeTypes": "PasswordChange", "HandlerAssembly": "{{TestPlugin.Assembly.Replace('\\', '/')}}", "HandlerClass": "{{TestPlugin.Class}}" } ] } }
            """);

            using IHost host = Build();
            IConfiguration config = host.Services.GetRequiredService<IConfiguration>();
            BerylliumOptions options = new();
            config.GetSection(BerylliumOptions.SectionName).Bind(options);

            DriverOptions driver = Assert.Single(options.Drivers);
            Assert.Equal("passwords", driver.Name);
            Assert.Empty(driver.Filter.ObjectClass);
            Assert.Empty(driver.Filter.Attributes);
            Assert.Equal([Ldap.EdirEventType.AddValue], options.EffectiveEventTypes);
            Assert.Equal(["userPassword"], options.EffectivePasswordAttributes);
            Assert.Equal(["loginTime"], options.EffectiveIgnoredAttributes);
            Assert.True(new SettingsValidator(configuration: config).Validate(null, options).Succeeded);
        }

        [Fact]
        public void Shipped_lists_are_empty_and_mean_the_defaults()
        {
            BerylliumOptions options = new();
            new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json")).Build()
                .GetSection(BerylliumOptions.SectionName).Bind(options);

            Assert.Empty(options.Drivers);
            Assert.Equal(BerylliumOptions.DefaultEventTypes, options.EffectiveEventTypes);
            Assert.Equal(BerylliumOptions.DefaultPasswordAttributes, options.EffectivePasswordAttributes);
            Assert.Equal(["modifyTimestamp", "modifiersName", "loginTime", "lastLoginTime"], options.EffectiveIgnoredAttributes);
        }
    }
}