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

    private static MonitoredSearch Users(string? dn = Account, string? password = "secret") =>
        new() { Name = "users", BaseDn = "ou=users,o=xiam", ServiceAccountDn = dn, ServiceAccountPassword = password };

    private static FilterWorker Worker(MonitoredSearch filter, CancellationTokenSource session) =>
        new(filter, new NoHandler(), null, null, NullLogger.Instance, session);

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
        using var worker = Worker(Users(dn: null, password: null), session);
        Assert.False(worker.IsOwnChange(Account));
    }

    [Fact]
    public void A_complete_account_or_none_is_valid()
    {
        Assert.Empty(Users().ServiceAccountProblems(0));
        Assert.Empty(Users(dn: null, password: null).ServiceAccountProblems(0));
        Assert.Empty(Users(dn: "", password: "").ServiceAccountProblems(0));
    }

    [Fact]
    public void A_half_configured_account_is_rejected_by_index_and_name()
    {
        var noPassword = Assert.Single(Users(password: null).ServiceAccountProblems(2));
        Assert.Contains("EDirectory:Filters:2 (\"users\")", noPassword);
        Assert.Contains("EDirectory__Filters__2__ServiceAccountPassword", noPassword);

        Assert.Contains("no ServiceAccountDn", Assert.Single(Users(dn: " ").ServiceAccountProblems(0)));
        Assert.Contains("not an LDAP DN", Assert.Single(Users(dn: "sync-users.services.xiam").ServiceAccountProblems(0)));
    }

    [Fact]
    public void The_validator_reports_every_filter()
    {
        var options = new EDirectoryOptions { Filters = [Users(password: null), Users(dn: null)] };
        var result = new FilterServiceAccountValidator().Validate(null, options);
        Assert.True(result.Failed);
        Assert.Equal(2, result.Failures!.Count());
    }

    [Fact]
    public void The_password_binds_from_configuration_and_never_shows_in_ToString()
    {
        var options = new EDirectoryOptions();
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EDirectory:Filters:0:Name"] = "users",
            ["EDirectory:Filters:0:ServiceAccountDn"] = Account,
            ["EDirectory:Filters:0:ServiceAccountPassword"] = "s3cr3t",
        }).Build().GetSection(EDirectoryOptions.SectionName).Bind(options);

        var filter = Assert.Single(options.Filters);
        Assert.Equal("s3cr3t", filter.ServiceAccountPassword);
        Assert.Equal($"users (service account {Account})", filter.ToString());
    }

    [Fact]
    public void A_handler_that_takes_its_filter_gets_it_and_others_still_work()
    {
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var filter = Users();

        var writing = Assert.IsType<WritingHandler>(FilterHandlerFactory.Instantiate(services, typeof(WritingHandler), filter));
        Assert.Same(filter, writing.Filter);
        Assert.IsType<NoHandler>(FilterHandlerFactory.Instantiate(services, typeof(NoHandler), filter));
    }

    private sealed class NoHandler : IDirectoryChangeHandler
    {
        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class WritingHandler(MonitoredSearch filter, Microsoft.Extensions.Logging.ILogger<WritingHandler> logger) : IDirectoryChangeHandler
    {
        public MonitoredSearch Filter { get; } = filter;
        public Microsoft.Extensions.Logging.ILogger Logger { get; } = logger;

        public Task HandleAsync(DirectoryChangeEvent change, CancellationToken ct) => Task.CompletedTask;
    }
}
