using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using Beryllium.API;
using Beryllium.Drivers;

namespace Beryllium.Tests.Doubles
{
    /// <summary>A <see cref="NullDriverBase"/> that notes which event method was called and runs the given script in it.</summary>
    internal sealed class ScriptedBaseHandler(Func<DirectoryChangeEvent, SourceChanges, CancellationToken, Task> script) : NullDriverBase
    {
        /// <summary>The names of the event methods called, in order.</summary>
        public ConcurrentQueue<string> Called { get; } = [];

        /// <summary>A handler whose script does not wait for anything.</summary>
        public static ScriptedBaseHandler Runs(Action<SourceChanges> script) => new((_, source, _) =>
        {
            script(source);
            return Task.CompletedTask;
        });

        protected override Task OnAdd(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Run(change, source, cancellationToken);

        protected override Task OnModify(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Run(change, source, cancellationToken);

        protected override Task OnDelete(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Run(change, source, cancellationToken);

        protected override Task OnModDn(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Run(change, source, cancellationToken);

        protected override Task OnPasswordChange(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Run(change, source, cancellationToken);

        protected override Task OnOther(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken) => Run(change, source, cancellationToken);

        private Task Run(DirectoryChangeEvent change, SourceChanges source, CancellationToken cancellationToken, [CallerMemberName] string method = "")
        {
            this.Called.Enqueue(method);
            return script(change, source, cancellationToken);
        }
    }
}