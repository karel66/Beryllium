using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Beryllium.Tests;

/// <summary>The server settings file ..\config\appsettings.json, outside the deployment folder.</summary>
public sealed class ServerSettingsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beryllium-server-" + Guid.NewGuid().ToString("N"));
    private string AppFolder => Path.Combine(_root, "Beryllium");

    public ServerSettingsTests()
    {
        Directory.CreateDirectory(AppFolder);
        File.WriteAllText(Path.Combine(AppFolder, "appsettings.json"), """
            { "Beryllium": { "Host": "shipped", "Credentials": { "User": "cn=shipped,o=sys" }, "Port": 636 } }
            """);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private IHost Build(params string[] args)
    {
        Startup? startup = null;
        var host = Program.CreateHostBuilder(
            ["--contentRoot=" + AppFolder, "--environment=Production", "--FileLogging:Directory=" + Path.Combine(_root, "logs"), .. args],
            AppFolder, s => startup = s).Build();
        startup!.Logger!.Dispose();
        return host;
    }

    [Fact]
    public void The_server_file_is_one_folder_up_in_config() =>
        Assert.Equal(Path.Combine(_root, "config", "appsettings.json"), Program.ServerSettingsPath(AppFolder));

    [Fact]
    public void The_server_file_overrides_appsettings_and_the_command_line_overrides_both()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        File.WriteAllText(Path.Combine(_root, "config", "appsettings.json"), """
            { "Beryllium": { "Host": "server", "Port": 1636 } }
            """);

        using var host = Build("--Beryllium:Port=2636");
        var config = host.Services.GetRequiredService<IConfiguration>();

        Assert.Equal("server", config["Beryllium:Host"]);              // server file over appsettings.json
        Assert.Equal("cn=shipped,o=sys", config["Beryllium:Credentials:User"]);  // kept from appsettings.json
        Assert.Equal("2636", config["Beryllium:Port"]);                // command line over the server file
    }

    [Fact]
    public void Without_a_server_file_appsettings_is_used()
    {
        using var host = Build();
        Assert.Equal("shipped", host.Services.GetRequiredService<IConfiguration>()["Beryllium:Host"]);
    }

    [Fact]
    public void Shipped_appsettings_have_safe_production_defaults()
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();
        var options = new Beryllium.Options.BerylliumOptions();
        config.GetSection(Beryllium.Options.BerylliumOptions.SectionName).Bind(options);

        Assert.False(options.IgnoreCertificateErrors);
        Assert.Empty(options.Host);
        Assert.True(string.IsNullOrEmpty(options.Rest.Seed));
        Assert.Null(options.Credentials?.Dn);
        Assert.True(string.IsNullOrEmpty(options.Credentials?.Password));
        Assert.True(new Beryllium.Options.SettingsValidator().Validate(null, options).Failed);
    }
}