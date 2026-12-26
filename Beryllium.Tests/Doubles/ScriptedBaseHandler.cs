using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

using Beryllium.API;

namespace Beryllium.Tests.Doubles
{
    /// <summary>
    /// A <see cref="HandlerBase"/> that notes which event method was called and runs the given script in it. The
    /// functions a derived handler may call are public here, so that the script can call them.
    /// </summary>
    internal sealed class ScriptedBaseHandler(Func<ScriptedBaseHandler, DirectoryChangeEvent, CancellationToken, Task> script) : HandlerBase
    {
        public new const string EventEntry = HandlerBase.EventEntry;

        /// <summary>The names of the event methods called, in order.</summary>
        public ConcurrentQueue<string> Called { get; } = [];

        /// <summary>A handler whose script does not wait for anything.</summary>
        public static ScriptedBaseHandler Runs(Action<ScriptedBaseHandler> script) => new((handler, _, _) =>
        {
            script(handler);
            return Task.CompletedTask;
        });

        protected override Task OnAdd(DirectoryChangeEvent change, CancellationToken cancellationToken) => Run(change, cancellationToken);

        protected override Task OnModify(DirectoryChangeEvent change, CancellationToken cancellationToken) => Run(change, cancellationToken);

        protected override Task OnDelete(DirectoryChangeEvent change, CancellationToken cancellationToken) => Run(change, cancellationToken);

        protected override Task OnModDn(DirectoryChangeEvent change, CancellationToken cancellationToken) => Run(change, cancellationToken);

        protected override Task OnPasswordChange(DirectoryChangeEvent change, CancellationToken cancellationToken) => Run(change, cancellationToken);

        protected override Task OnOther(DirectoryChangeEvent change, CancellationToken cancellationToken) => Run(change, cancellationToken);

        private Task Run(DirectoryChangeEvent change, CancellationToken cancellationToken, [CallerMemberName] string method = "")
        {
            this.Called.Enqueue(method);
            return script(this, change, cancellationToken);
        }

        public new void AddSourceAttributeValue(string attribute, string value, string dn = EventEntry) => base.AddSourceAttributeValue(attribute, value, dn);

        public new void AddSourceAttributeValue(string attribute, byte[] value, string dn = EventEntry) => base.AddSourceAttributeValue(attribute, value, dn);

        public new void SetSourceAttributeValue(string attribute, string value, string dn = EventEntry) => base.SetSourceAttributeValue(attribute, value, dn);

        public new void SetSourceAttributeValue(string attribute, byte[] value, string dn = EventEntry) => base.SetSourceAttributeValue(attribute, value, dn);

        public new void DeleteSourceAttributeValue(string attribute, string value, string dn = EventEntry) => base.DeleteSourceAttributeValue(attribute, value, dn);

        public new void DeleteSourceAttributeValue(string attribute, byte[] value, string dn = EventEntry) => base.DeleteSourceAttributeValue(attribute, value, dn);

        public new void AddSourceAttribute(string attribute, IEnumerable<string> values, string dn = EventEntry) => base.AddSourceAttribute(attribute, values, dn);

        public new void AddSourceAttribute(string attribute, IEnumerable<byte[]> values, string dn = EventEntry) => base.AddSourceAttribute(attribute, values, dn);

        public new void SetSourceAttribute(string attribute, IEnumerable<string> values, string dn = EventEntry) => base.SetSourceAttribute(attribute, values, dn);

        public new void SetSourceAttribute(string attribute, IEnumerable<byte[]> values, string dn = EventEntry) => base.SetSourceAttribute(attribute, values, dn);

        public new void DeleteSourceAttribute(string attribute, string dn = EventEntry) => base.DeleteSourceAttribute(attribute, dn);

        public new void AddSourceObject(string dn, string objectClass, params EntryAttribute[] attributes) => base.AddSourceObject(dn, objectClass, attributes);

        public new void DeleteSourceObject(string dn = EventEntry) => base.DeleteSourceObject(dn);

        public new void RenameSourceObject(string newRdn, string dn = EventEntry) => base.RenameSourceObject(newRdn, dn);

        public new void MoveSourceObject(string newSuperior, string dn = EventEntry) => base.MoveSourceObject(newSuperior, dn);

        public new void WriteBackRecord(ChangeRecord record) => base.WriteBackRecord(record);
    }
}