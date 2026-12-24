using Beryllium.API;
using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Gives every filter a <see cref="PluginFilterHandler"/> around a new instance of its
    /// <see cref="FilterOptions.HandlerClass"/>. The class is created with the service's services, so its constructor may
    /// take <c>ILogger&lt;T&gt;</c>, <c>ILoggerFactory</c>, <c>TimeProvider</c>, <c>IConfiguration</c>, <c>IDirectoryReader</c> or <c>IIdGenerator</c>, plus the filter's own settings section
    /// (<c>Beryllium:Filters:N</c>) as <c>IConfigurationSection</c>; <see cref="HandlerConstructor"/> picks the constructor.
    /// One instance per filter lives as long as the monitor.
    /// </summary>
    public sealed class FilterHandlerFactory(IServiceProvider services, HandlerAssemblyLoader loader, BerylliumOptions options,
        IConfiguration configuration) : IFilterHandlerFactory
    {
        public IFilterHandler Create(FilterOptions filter)
        {
            Type type = loader.Resolve(filter.HandlerAssembly, filter.HandlerClass);
            int index = options.Filters.IndexOf(filter);
            IConfigurationSection section = configuration.GetSection(
                $"{BerylliumOptions.SectionName}:Filters:{(index < 0 ? filter.Name : index.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
            IDirectoryChangeHandler handler;
            try
            {
                handler = HandlerConstructor.Create(type, services, section);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Filter \"{filter.Name}\": {type.FullName} from {filter.HandlerAssembly} could not be created: {ex.Message}", ex);
            }
            return ActivatorUtilities.CreateInstance<PluginFilterHandler>(services, filter, handler);
        }

    }
}