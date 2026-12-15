using Beryllium.Ldap;
using Beryllium.Options;

using Microsoft.Extensions.Configuration;

namespace Beryllium.Tests;

public class OptionsBindingTests
{
    private static BerylliumOptions Bind(Dictionary<string, string?> values)
    {
        var options = new BerylliumOptions();
        new ConfigurationBuilder().AddInMemoryCollection(values).Build()
            .GetSection(BerylliumOptions.SectionName).Bind(options);
        return options;
    }

    [Fact]
    public void Unconfigured_lists_fall_back_to_defaults()
    {
        var options = Bind([]);

        Assert.Equal(BerylliumOptions.DefaultEventTypes, options.EffectiveEventTypes);
        Assert.Equal(BerylliumOptions.DefaultPasswordAttributes, options.EffectivePasswordAttributes);
    }

    [Fact]
    public void Configured_event_types_replace_the_defaults_and_accept_names_or_numbers()
    {
        var options = Bind(new()
        {
            ["Beryllium:EventTypes:0"] = "AddValue",
            ["Beryllium:EventTypes:1"] = "214",
        });

        Assert.Equal([EdirEventType.AddValue, (EdirEventType)214], options.EffectiveEventTypes);
    }

    [Fact]
    public void Filters_bind_scope_and_change_type_flags()
    {
        var options = Bind(new()
        {
            ["Beryllium:Filters:0:Name"] = "users",
            ["Beryllium:Filters:0:BaseDn"] = "ou=users,o=xiam",
            ["Beryllium:Filters:0:Scope"] = "OneLevel",
            ["Beryllium:Filters:0:ChangeTypes"] = "Add, Modify, PasswordChange",
        });

        var filter = Assert.Single(options.Filters);
        Assert.Equal(SearchScope.OneLevel, filter.Scope);
        Assert.Equal(ChangeTypes.Add | ChangeTypes.Modify | ChangeTypes.PasswordChange, filter.ChangeTypes);
        Assert.Equal("(objectClass=*)", filter.Filter);
    }

    [Theory]
    [InlineData(SearchScope.Base, 0)]
    [InlineData(SearchScope.OneLevel, 1)]
    [InlineData(SearchScope.Subtree, 2)]
    public void Scope_maps_to_ldap_constants(SearchScope scope, int expected) =>
        Assert.Equal(expected, scope.ToLdapScope());
}