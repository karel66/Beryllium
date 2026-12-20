using Beryllium.API;
using Beryllium.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Spots the value removals eDirectory sends after a DeleteEntry, one DeleteValue for every value of the entry, all at
    /// once, so they are skipped without a search that would only answer "no such object". Runs on the event reader, which
    /// sees every event of the stream in order before any filter picks its own: what shows that the entry exists again (a
    /// create, a rename or move onto the DN, a value added) clears the note even when no filter takes that event. Events
    /// read back from disk or kept from an earlier session never come here, so a delete seen before a gap, when the entry
    /// may have been created again, saves no search. One per session; not thread-safe.
    /// </summary>
    internal sealed class DeleteTracker
    {
        /// <summary>
        /// How long after a delete, by the time the events were received, its DeleteValue events are taken as gone. The
        /// limit only keeps the list of deleted entries short: anything showing that the entry exists again clears it.
        /// </summary>
        internal static readonly TimeSpan GoneFor = TimeSpan.FromSeconds(2);

        private const int PruneAt = 1024;

        private readonly Dictionary<string, DateTimeOffset> _deleted = new(DN.Comparer); // entry → until when

        /// <summary>
        /// Notes a change received at <paramref name="receivedAt"/>; returns whether it is a DeleteValue on an entry deleted
        /// moments before (gone, as a search would say). A DeleteAttribute is never one: eDirectory sends it for a modify
        /// of a live entry, not after a delete.
        /// </summary>
        public bool IsRemovalAfterDelete(int eventType, ClassifiedEvent change, DateTimeOffset receivedAt)
        {
            if (change.ChangeType == DirectoryChangeType.Delete)
            {
                if (this._deleted.Count >= PruneAt)
                {
                    foreach (KeyValuePair<string, DateTimeOffset> old in this._deleted.Where(d => d.Value <= receivedAt).ToList())
                    {
                        _ = this._deleted.Remove(old.Key);
                    }
                }

                this._deleted[change.Dn] = receivedAt + GoneFor;
                return false;
            }

            if (this._deleted.Count == 0)
            {
                return false;
            }

            if (eventType == (int)EdirEventType.DeleteValue && change.Attribute is { Kind: AttributeChangeKind.Removed }
                && this._deleted.TryGetValue(change.Dn, out DateTimeOffset until))
            {
                if (receivedAt < until)
                {
                    return true;
                }

                _ = this._deleted.Remove(change.Dn);
            }
            else if (change.ChangeType is DirectoryChangeType.Add or DirectoryChangeType.ModDn
                     || change.Attribute is { Kind: AttributeChangeKind.Added })
            {
                _ = this._deleted.Remove(change.Dn);
            }
            return false;
        }
    }
}