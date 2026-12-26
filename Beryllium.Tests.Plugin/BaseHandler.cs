using Beryllium.API;

namespace Beryllium.Tests.Plugin
{
    /// <summary>
    /// Sets the <c>description</c> of a new entry to its DN, as a handler built on <see cref="HandlerBase"/>. It also
    /// writes after an <c>await</c>.
    /// </summary>
    public sealed class BaseHandler : HandlerBase
    {
        protected override async Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken)
        {
            await Task.Yield();
            _ = source.SetAttribute("description", change.Dn);
        }
    }
}