using Beryllium.Ldap;
using Beryllium.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Novell.Directory.Ldap;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace Beryllium.Tests.Receiver;

/// <summary>
/// Sets or removes a user's title as the monitor account, to make a change the service reports.
/// Usage: touch &lt;dn&gt; set &lt;value&gt; | clear. Reads the service's appsettings.json and appsettings.Development.json,
/// copied next to this program from the Beryllium project.
/// </summary>
internal static class Touch
{
    public static async Task RunAsync(string[] args)
    {
        if (args is not ([_, "set", _] or [_, "clear"]))
        {
            Console.Error.WriteLine("Usage: touch <dn> set <value> | clear");
            Environment.ExitCode = 2;
            return;
        }

        var options = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .AddJsonFile("appsettings.Development.json", optional: true)
            .Build().GetSection("Beryllium").Get<BerylliumOptions>()!;
        using var connection = await new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance)
            .CreateBoundConnectionAsync(CancellationToken.None);
        var modification = args[1] == "set"
            ? new LdapModification(LdapModification.Replace, new LdapAttribute("title", args[2]))
            : new LdapModification(LdapModification.Delete, new LdapAttribute("title"));
        await connection.ModifyAsync(args[0], modification, CancellationToken.None);
        Console.WriteLine($"{args[1]} title on {args[0]}");
    }
}
