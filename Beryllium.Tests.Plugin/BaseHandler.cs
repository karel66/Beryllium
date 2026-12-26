using Beryllium.API;

namespace Beryllium.Tests.Plugin
{
    /// <summary>
    /// Sets the <c>description</c> of a new entry to its DN, as a handler built on <see cref="HandlerBase"/>. It leaves a
    /// timer running that captured the event's context, as a library may do; that must not keep the handler loaded.
    /// </summary>
    public sealed class BaseHandler : HandlerBase
    {
        protected override async Task OnAdd(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            _ = Task.Delay(TimeSpan.FromMinutes(1), CancellationToken.None).ContinueWith(GC.KeepAlive, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            await Task.Yield();
            SetSourceAttributeValue("description", change.Dn);
        }
    }
}