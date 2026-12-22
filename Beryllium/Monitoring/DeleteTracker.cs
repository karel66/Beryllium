using Beryllium.API;
using Beryllium.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Spots the value removals eDirectory sends after a DeleteEntry, one DeleteValue for every value of the entry, all at
    /// once, so they are not reported as changes of their own. A move sends the same for the old DN after its
    /// MoveSourceEntry, although the entry keeps its values. Runs on the event reader, which sees every event
    /// of the stream in order before any filter picks its own: what shows that the entry exists again (a create, a rename
    /// or move onto the DN, a value added) clears the note even when no filter takes that event. One per session, since the entry may be created again while no stream is open; not thread-safe.
    /// </summary>
    internal sealed class DeleteTracker(TimeProvider time)
    {
        /// <summary>
        /// How long after a delete or move, or after the last DeleteValue that followed it, the entry's next DeleteValue is still
        /// taken as part of it. Counted anew from each one, so deleting an
        /// entry with very many values (a large group) is covered to the end. The limit only keeps the list of deleted
        /// entries short: anything showing that the entry exists again clears it.
        /// </summary>
        internal static readonly TimeSpan GoneFor = TimeSpan.FromSeconds(2);

        /// <summary>Expired notes are first removed when there are this many.</summary>
        internal const int PruneAt = 1024;

        private readonly Dictionary<string, long> _deleted = new(DN.Comparer); // entry → TimeProvider.GetTimestamp of its last removal

        // Grows with what a removal leaves, so that deleting very many entries at once does not go through all of them
        // for each one.
        private int _pruneAt = PruneAt;

        /// <summary>Entries noted as gone, expired ones included (tests).</summary>
        internal int Count => this._deleted.Count;

        /// <summary>How often the expired notes were removed (tests).</summary>
        internal int Prunes { get; private set; }

        /// <summary>
        /// Notes a change just received; returns whether it is a DeleteValue on an entry deleted,
        /// or a DN moved away from, moments before. A DeleteAttribute is never one: eDirectory sends it for a modify
        /// of a live entry, not after a delete.
        /// </summary>
        public bool IsRemovalAfterDelete(int eventType, ClassifiedEvent change)
        {
            if (change.ChangeType == DirectoryChangeType.Delete)
            {
                NoteGone(change.Dn);
                return false;
            }

            if (eventType == (int)EdirEventType.MoveSourceEntry && change.PreviousDn is not null)
            {
                _ = this._deleted.Remove(change.Dn);
                NoteGone(change.PreviousDn);
                return false;
            }

            if (this._deleted.Count == 0)
            {
                return false;
            }

            if (eventType == (int)EdirEventType.DeleteValue && change.Attribute is { Kind: AttributeChangeKind.Removed }
                && this._deleted.TryGetValue(change.Dn, out long goneAt))
            {
                if (time.GetElapsedTime(goneAt) < GoneFor)
                {
                    this._deleted[change.Dn] = time.GetTimestamp();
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

        private void NoteGone(string dn)
        {
            long now = time.GetTimestamp();
            if (this._deleted.Count >= this._pruneAt)
            {
                foreach (KeyValuePair<string, long> old in this._deleted.Where(d => time.GetElapsedTime(d.Value, now) >= GoneFor).ToList())
                {
                    _ = this._deleted.Remove(old.Key);
                }
                this._pruneAt = Math.Max(PruneAt, this._deleted.Count * 2);
                this.Prunes++;
            }

            this._deleted[dn] = now;
        }
    }
}