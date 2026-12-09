using Beryllium.Handlers;
using Beryllium.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Beryllium.Tests;

public class FilterHandlerTests
{
    [Theory]
    [InlineData("users", "UsersHandler")]
    [InlineData("groups", "GroupsHandler")]
    [InlineData("hr-users", "HrUsersHandler")]
    [InlineData("rename move_test", "RenameMoveTestHandler")]
    [InlineData("HR", "HRHandler")]
    public void Handler_class_name_is_the_PascalCase_filter_name(string filter, string expected) =>
        Assert.Equal(expected, FilterHandlerFactory.HandlerClassName(filter));

    [Theory]
    [InlineData("users", typeof(UsersHandler))]
    [InlineData("Groups", typeof(GroupsHandler))]
    public void Configured_filters_have_their_handler_classes(string filter, Type expected) =>
        Assert.Equal(expected, FilterHandlerFactory.FindHandlerType(filter));

    [Fact]
    public void Factory_creates_the_handler_with_its_dependencies()
    {
        using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
            .BuildServiceProvider();

        var handler = new FilterHandlerFactory(services).Create(new MonitoredSearch { Name = "users" });

        Assert.IsType<UsersHandler>(handler);
    }

    [Fact]
    public void A_filter_without_a_handler_class_is_rejected_by_name()
    {
        var options = new EDirectoryOptions
        {
            Filters = [new MonitoredSearch { Name = "users" }, new MonitoredSearch { Name = "printers" }],
        };

        var result = new FilterHandlerValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("PrintersHandler", result.FailureMessage);
        Assert.DoesNotContain("UsersHandler", result.FailureMessage);
        Assert.Throws<InvalidOperationException>(() =>
            new FilterHandlerFactory(new ServiceCollection().BuildServiceProvider()).Create(new MonitoredSearch { Name = "printers" }));
    }

    [Theory]
    [InlineData("2fa-users")]
    [InlineData("1st-floor")]
    public void A_filter_name_that_cannot_give_a_class_name_is_rejected(string filter)
    {
        var result = new FilterHandlerValidator().Validate(null, new EDirectoryOptions { Filters = [new MonitoredSearch { Name = filter }] });

        Assert.True(result.Failed);
        Assert.Contains("must start with a letter", result.FailureMessage);
    }
}
