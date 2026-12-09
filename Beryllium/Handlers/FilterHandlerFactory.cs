using System.Reflection;
using System.Text;
using Beryllium.Options;
using Microsoft.Extensions.Options;

namespace Beryllium.Handlers;

/// <summary>Creates the handler for a filter.</summary>
public interface IFilterHandlerFactory
{
    IDirectoryChangeHandler Create(MonitoredSearch filter);
}

/// <summary>
/// Finds the handler class of a filter by name: the filter name in PascalCase plus "Handler", for example
/// "users" → UsersHandler and "hr-users" → HrUsersHandler. The class must implement <see cref="IDirectoryChangeHandler"/>,
/// live in this assembly and may take any registered service in its constructor, plus its filter's
/// <see cref="MonitoredSearch"/> (for the service account, see <see cref="Ldap.LdapConnectionFactory.CreateServiceAccountConnectionAsync"/>).
/// </summary>
public sealed class FilterHandlerFactory(IServiceProvider services) : IFilterHandlerFactory
{
    public IDirectoryChangeHandler Create(MonitoredSearch filter)
    {
        if (Problem(filter.Name) is { } problem)
            throw new InvalidOperationException(problem);
        return Instantiate(services, FindHandlerType(filter.Name)!, filter);
    }

    /// <summary>Creates a handler from the services; the filter is passed only to handlers whose constructor takes it.</summary>
    internal static IDirectoryChangeHandler Instantiate(IServiceProvider services, Type type, MonitoredSearch filter)
    {
        bool wantsFilter = type.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(MonitoredSearch)));
        return (IDirectoryChangeHandler)(wantsFilter
            ? ActivatorUtilities.CreateInstance(services, type, filter)
            : ActivatorUtilities.CreateInstance(services, type));
    }

    /// <summary>"users" → "UsersHandler", "hr-users" → "HrUsersHandler".</summary>
    public static string HandlerClassName(string filterName)
    {
        var name = new StringBuilder();
        foreach (string part in filterName.SplitWhere(c => !char.IsLetterOrDigit(c)))
            if (part.Length > 0)
                name.Append(char.ToUpperInvariant(part[0])).Append(part, 1, part.Length - 1);
        return name.Append("Handler").ToString();
    }

    /// <summary>The handler class of a filter; null when there is none, or more than one (see <see cref="Problem"/>).</summary>
    public static Type? FindHandlerType(string filterName)
    {
        var matches = Matches(filterName);
        return matches.Length == 1 ? matches[0] : null;
    }

    /// <summary>Why a filter has no usable handler class, or null when it has exactly one.</summary>
    public static string? Problem(string filterName)
    {
        string className = HandlerClassName(filterName);
        if (!char.IsLetter(className[0]))
            return $"filter \"{filterName}\" must start with a letter: its handler class would be {className}, which is not a valid class name";

        var matches = Matches(filterName);
        return matches.Length switch
        {
            1 => null,
            0 => $"filter \"{filterName}\" needs a class {className} that implements {nameof(IDirectoryChangeHandler)}",
            _ => $"filter \"{filterName}\" matches more than one handler class: {string.Join(", ", matches.Select(t => t.FullName))}",
        };
    }

    private static Type[] Matches(string filterName)
    {
        string className = HandlerClassName(filterName);
        return HandlerTypes.Value.Where(t => string.Equals(t.Name, className, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private static readonly Lazy<Type[]> HandlerTypes = new(() =>
        typeof(IDirectoryChangeHandler).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IDirectoryChangeHandler).IsAssignableFrom(t))
            .ToArray());
}

/// <summary>Fails startup when a filter has no single handler class, naming the class that is missing.</summary>
public sealed class FilterHandlerValidator : IValidateOptions<EDirectoryOptions>
{
    public ValidateOptionsResult Validate(string? name, EDirectoryOptions options)
    {
        var missing = options.Filters
            .Where(f => !string.IsNullOrWhiteSpace(f.Name))
            .Select(f => FilterHandlerFactory.Problem(f.Name))
            .OfType<string>()
            .ToList();
        return missing.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(missing);
    }
}

internal static class StringSplitExtensions
{
    public static IEnumerable<string> SplitWhere(this string text, Func<char, bool> isSeparator)
    {
        int start = 0;
        for (int i = 0; i <= text.Length; i++)
        {
            if (i == text.Length || isSeparator(text[i]))
            {
                yield return text[start..i];
                start = i + 1;
            }
        }
    }
}
