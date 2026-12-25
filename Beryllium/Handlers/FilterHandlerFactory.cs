using Beryllium.API;
using Beryllium.Options;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Gives every filter a <see cref="PluginFilterHandler"/> around a new instance of its
    /// <see cref="FilterOptions.HandlerClass"/>. The class is created with the service's services, so its constructor may
    /// take <c>ILogger&lt;T&gt;</c>, <c>ILoggerFactory</c>, <c>TimeProvider</c>, <c>IConfiguration</c>, <c>IDirectoryReader</c> or <c>IIdGenerator</c>, plus the filter's own settings section
    /// (<c>Beryllium:Filters:N</c>, the one with its name) as <c>IConfigurationSection</c>; <see cref="HandlerConstructor"/> picks the constructor.
    /// One instance per filter lives until the service stops or the handlers are paused (<see cref="HandlerControl"/>).
    /// </summary>
    public sealed class FilterHandlerFactory(IServiceProvider services, HandlerAssemblyLoader loader, IConfiguration configuration) : IFilterHandlerFactory
    {
        public IFilterHandler Create(FilterOptions filter)
        {
            return Create(filter, configuration);
        }

        /// <summary>The filter's handler, which gets its settings from <paramref name="settings"/>, not those the service started with.</summary>
        public IFilterHandler Create(FilterOptions filter, IConfiguration settings)
        {
            Type type = loader.Resolve(filter.HandlerAssembly, filter.HandlerClass);
            IConfigurationSection filters = settings.GetSection($"{BerylliumOptions.SectionName}:{nameof(BerylliumOptions.Filters)}");
            IConfigurationSection section = filters.GetChildren().FirstOrDefault(f => f[nameof(FilterOptions.Name)] == filter.Name)
                ?? filters.GetSection(filter.Name); // an empty one: the filter is not from the settings
            IDirectoryChangeHandler handler;
            try
            {
                handler = HandlerConstructor.Create(type, services, settings, section);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Filter \"{filter.Name}\": {type.FullName} from {filter.HandlerAssembly} could not be created: {ex.Message}", ex);
            }
            return ActivatorUtilities.CreateInstance<PluginFilterHandler>(services, filter, handler);
        }
    }
}