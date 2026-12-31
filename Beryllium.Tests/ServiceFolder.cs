using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.Extensions.Hosting;

namespace Beryllium.Tests
{
    /// <summary>A folder with a server settings file a test can change, and the service's host built from it.</summary>
    internal sealed class ServiceFolder : IDisposable
    {
        private readonly List<Startup> _started = [];
        private readonly string _root = Path.Combine(Path.GetTempPath(), "beryllium-service-" + Guid.NewGuid().ToString("N"));

        public ServiceFolder(params JsonObject[] drivers)
        {
            _ = Directory.CreateDirectory(Path.Combine(this._root, "Beryllium"));
            _ = Directory.CreateDirectory(Path.Combine(this._root, "config"));
            this.Settings = new JsonObject
            {
                ["Beryllium"] = new JsonObject
                {
                    ["Host"] = "ldap.test",
                    ["PendingEventsDirectory"] = this.PendingEvents,
                    ["Drivers"] = new JsonArray([.. drivers]),
                },
            };
            Save();
        }

        /// <summary>The server settings file's content; <see cref="Save"/> writes it.</summary>
        public JsonObject Settings { get; }

        public JsonObject Beryllium => this.Settings["Beryllium"]!.AsObject();

        public JsonArray Drivers => this.Beryllium["Drivers"]!.AsArray();

        public string PendingEvents => Path.Combine(this._root, "pending");

        public string File(string name) => Path.Combine(this._root, name);

        public static JsonObject Driver(string name, string assembly, string handlerClass, params (string Key, string Value)[] settings)
        {
            JsonObject driver = new() { ["Name"] = name, ["Filter"] = new JsonObject { ["BaseDn"] = $"ou={name},o=x" }, ["HandlerAssembly"] = assembly, ["HandlerClass"] = handlerClass };
            foreach ((string key, string value) in settings)
            {
                driver[key] = value;
            }
            return driver;
        }

        public void Save() => System.IO.File.WriteAllText(Path.Combine(this._root, "config", "appsettings.json"),
            this.Settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        /// <summary>The service's folder, where Beryllium.exe would be; the server settings file is in <c>..\config</c>.</summary>
        public string ServiceDirectory => Path.Combine(this._root, "Beryllium");

        /// <summary>The command line that makes the host read this folder's settings and log to <c>logs</c> in it.</summary>
        public string[] Arguments => ["--contentRoot=" + this.ServiceDirectory, "--environment=Production", "--FileLogging:Directory=" + File("logs")];

        /// <summary>The host as the service builds it, not started. Dispose it before this folder.</summary>
        public IHost Build()
        {
            return Program.CreateHostBuilder(this.Arguments, this.ServiceDirectory, this._started.Add).Build();
        }

        public void Dispose()
        {
            this._started.ForEach(static s => s.Logger?.Dispose()); // closes the log file
            Directory.Delete(this._root, recursive: true);
        }
    }
}