using Beryllium.Handlers;
using Beryllium.Options;

namespace Beryllium.Tests.Doubles
{
    /// <summary>Gives each filter the handler <paramref name="create"/> makes for it.</summary>
    internal sealed class DelegateHandlerFactory(Func<FilterOptions, IFilterHandler> create) : IFilterHandlerFactory
    {
        /// <summary>Every filter gets <paramref name="handler"/>.</summary>
        public DelegateHandlerFactory(IFilterHandler handler)
            : this(_ => handler)
        {
        }

        public IFilterHandler Create(FilterOptions filter)
        {
            return create(filter);
        }
    }
}