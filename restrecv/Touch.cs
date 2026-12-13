#:property TargetFramework=net10.0-windows
#:project C:/Users/karel/source/repos/PROVEN/Beryllium/Beryllium/Beryllium.csproj

// dotnet run Touch.cs -- <dn> set <value> | clear  — sets or removes the user's title as the monitor account.
using Beryllium.Ldap;
using Beryllium.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Novell.Directory.Ldap;
using MsOptions = Microsoft.Extensions.Options.Options;

var dir = "C:/Users/karel/source/repos/PROVEN/Beryllium/Beryllium";
var options = new ConfigurationBuilder().AddJsonFile($"{dir}/appsettings.json").AddJsonFile($"{dir}/appsettings.Development.json")
    .Build().GetSection("Beryllium").Get<BerylliumOptions>()!;
using var c = await new LdapConnectionFactory(MsOptions.Create(options), NullLogger<LdapConnectionFactory>.Instance)
    .CreateBoundConnectionAsync(CancellationToken.None);
var mod = args[1] == "set"
    ? new LdapModification(LdapModification.Replace, new LdapAttribute("title", args[2]))
    : new LdapModification(LdapModification.Delete, new LdapAttribute("title"));
await c.ModifyAsync(args[0], mod, CancellationToken.None);
Console.WriteLine($"{args[1]} title on {args[0]}");
