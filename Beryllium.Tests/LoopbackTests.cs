using Beryllium.API;
using Beryllium.Handlers;
using Beryllium.Monitoring;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests;

public class LoopbackTests
{
    private const string Account = "cn=sync-users,ou=services,o=xiam";

    private const string Url = "https://idm.example/beryllium/users";

    private static MonitoredSearch Users(string? dn = Account, string? url = Url) =>
        new() { Name = "users", BaseDn = "ou=users,o=xiam", Account = dn is null ? null : new Credentials { User = dn }, Url = url };

    private static FilterWorker Worker(MonitoredSearch filter, CancellationTokenSource session) =>
        new(filter, new NoHandler(), NullLogger.Instance, session);

    [Theory]
    [InlineData(Account, true)]
    [InlineData("CN=Sync-Users, OU=Services, O=XIAM", true)] // case and spaces do not matter
    [InlineData("cn=admin,ou=services,o=xiam", false)]
    [InlineData("cn=sync-users,ou=other,o=xiam", false)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void Changes_by_the_filters_own_account_are_recognised(string? perpetrator, bool own)
    {
        using var session = new CancellationTokenSource();
        using var worker = Worker(Users(), session);
        Assert.Equal(own, worker.IsOwnChange(perpetrator));
    }

    [Fact]
    public void Without_an_account_nothing_is_skipped()
    {
        using var session = new CancellationTokenSource();
        using var worker = Worker(Users(dn: null), session);
        Assert.False(worker.IsOwnChange(Account));
    }

    [Theory]
    [InlineData(Account)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void An_LDAP_DN_or_no_account_is_valid(string? dn) => Assert.Empty(Users(dn).Problems(0));

    [Fact]
    public void An_account_that_is_not_a_DN_is_rejected_by_index_and_name()
    {
        var problem = Assert.Single(Users(dn: "sync-users.services.xiam").Problems(2));
        Assert.StartsWith("Beryllium:Filters:2:Account (filter \"users\")", problem);
        Assert.Contains("not an LDAP DN", problem);
    }

    [Theory]
    [InlineData("https://idm.example/beryllium/users", null)]
    [InlineData("http://localhost:5080/events", null)]
    [InlineData("http://127.0.0.1/events", null)]
    [InlineData("http://idm.example/events", "must use https")]
    [InlineData("ftp://idm.example/events", "not an absolute http or https URL")]
    [InlineData("/events", "not an absolute http or https URL")]
    [InlineData("", "no Url is set")]
    [InlineData(null, "no Url is set")]
    public void A_url_must_be_https_or_local_http(string? url, string? problem)
    {
        var problems = Users(url: url).Problems(1).ToList();
        if (problem is null)
        {
            Assert.Empty(problems);
        }
        else
        {
            Assert.Contains(problem, Assert.Single(problems));
        }
    }

    [Fact]
    public void A_protected_password_decrypts_only_to_itself()
    {
        string value = ProtectedPassword.Protect("pä$$ wörd", [TestCertificates.Default]);
        Assert.NotEqual(value, ProtectedPassword.Protect("pä$$ wörd", [TestCertificates.Default])); // a new content key every time
        Assert.Equal("pä$$ wörd", ProtectedPassword.Unprotect(value));
        Assert.Throws<InvalidOperationException>(() => ProtectedPassword.Unprotect("pä$$ wörd"));
    }

    [Fact]
    public void The_protect_command_writes_a_value_that_decrypts_to_the_password()
    {
        var output = new StringWriter();
        var error = new StringWriter();

        int exit = Program.Protect(new StringReader("s3cr3t\n"), output, error, interactive: false, [TestCertificates.Default]);

        Assert.Equal(0, exit);
        string value = output.ToString().Trim();
        Assert.DoesNotContain("s3cr3t", value);
        Assert.Equal("s3cr3t", ProtectedPassword.Unprotect(value));
        Assert.Equal(1, Program.Protect(new StringReader(""), new StringWriter(), error, interactive: false, [TestCertificates.Default]));
    }

    [Fact]
    public void The_validator_reports_every_filter()
    {
        var options = new BerylliumOptions { Filters = [Users(dn: "not a dn"), Users(url: "http://idm.example/")], Rest = { Seed = RequestSignerTests.TestSeed } };
        var result = new SettingsValidator().Validate(null, options);
        Assert.True(result.Failed);
        Assert.Equal(2, result.Failures!.Count());
    }

    [Fact]
    public void The_monitor_account_and_its_password_are_checked()
    {
        var options = new BerylliumOptions
        {
            Credentials = new Credentials { User = "cn=admin,ou=users,o=sys", Password = "plain" },
            Filters = [Users()],
            Rest = { Seed = RequestSignerTests.TestSeed },
        };
        var problem = Assert.Single(new SettingsValidator().Validate(null, options).Failures!);
        Assert.StartsWith("Beryllium:Credentials (monitor account): Password cannot be decrypted", problem);

        options.Credentials.Password = null;
        Assert.Contains("Beryllium__Credentials__Password", Assert.Single(new SettingsValidator().Validate(null, options).Failures!));

        options.Credentials = null; // anonymous
        Assert.True(new SettingsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void Account_and_url_bind_from_configuration()
    {
        var options = new BerylliumOptions();
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Beryllium:Filters:0:Name"] = "users",
            ["Beryllium:Filters:0:Account:User"] = Account,
            ["Beryllium:Filters:0:Url"] = "https://idm.example/users",
            ["Beryllium:Rest:TimeoutSeconds"] = "5",
        }).Build().GetSection(BerylliumOptions.SectionName).Bind(options);

        var filter = Assert.Single(options.Filters);
        Assert.Equal(Account, filter.ServiceAccountDn);
        Assert.Equal(5, options.Rest.TimeoutSeconds);
        Assert.Equal(300, options.Rest.MaxRetryDelaySeconds);
        Assert.Equal($"users (account {Account}) → https://idm.example/users", filter.ToString());
    }

    private sealed class NoHandler : IDirectoryChangeHandler
    {
        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;
    }
}