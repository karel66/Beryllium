using Beryllium.API;
using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>Creates the handler for a filter.</summary>
    public interface IFilterHandlerFactory
    {
        IFilterHandler Create(MonitoredSearch filter);
    }

    /// <summary>
    /// Gives every filter a <see cref="PluginFilterHandler"/> around a new instance of the handler class of its
    /// <see cref="MonitoredSearch.Assembly"/>. The class is created with the service's services, so its constructor may
    /// take <c>ILogger&lt;T&gt;</c>, <c>TimeProvider</c> or <c>IConfiguration</c>, plus the filter's own settings section
    /// (<c>Beryllium:Filters:N</c>) as <c>IConfigurationSection</c>. One instance per filter lives as long as the monitor.
    /// </summary>
    public sealed class FilterHandlerFactory(IServiceProvider services, HandlerAssemblyLoader loader, BerylliumOptions options,
        IConfiguration configuration) : IFilterHandlerFactory
    {
        public IFilterHandler Create(MonitoredSearch filter)
        {
            Type type = loader.Resolve(options.Handlers.Path, filter.Assembly);
            int index = options.Filters.IndexOf(filter);
            IConfigurationSection section = configuration.GetSection(
                $"{BerylliumOptions.SectionName}:Filters:{(index < 0 ? filter.Name : index.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
            // ActivatorUtilities needs every given argument to be taken, so the section goes only to a class that asks for it.
            object[] arguments = type.GetConstructors().Any(c => c.GetParameters().Any(p => p.ParameterType == typeof(IConfigurationSection)))
                ? [section]
                : [];
            IDirectoryChangeHandler handler;
            try
            {
                handler = (IDirectoryChangeHandler)ActivatorUtilities.CreateInstance(services, type, arguments);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Filter \"{filter.Name}\": {type.FullName} from {filter.Assembly} could not be created: {ex.Message}", ex);
            }
            return ActivatorUtilities.CreateInstance<PluginFilterHandler>(services, filter, handler);
        }
    }
}