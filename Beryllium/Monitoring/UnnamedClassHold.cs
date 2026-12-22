using Beryllium.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Holds the events of an entry whose class eDirectory has not named yet, for the filters that match on
    /// <see cref="Beryllium.Options.FilterOptions.ObjectClass"/>. The CreateEntry of a new entry and the AddValue events
    /// of the values it was created with carry an empty class; the events that follow at once (cn is removed and added
    /// again, GUID is added) name it. Held events are then delivered in event order to the filters that take the class, and
    /// dropped for the others. An entry whose class is never named is delivered anyway, with a warning, rather than lose a
    /// creation. Held events are in memory only, so a crash meanwhile loses them. One per session, on the event reader;
    /// not thread-safe.
    /// </summary>
    internal sealed class UnnamedClassHold(ILogger logger)
    {
        /// <summary>How long after the last event held for an entry its class is waited for, by the time events were received.</summary>
        internal static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(5);

        /// <summary>
        /// The class eDirectory names for an entry it has not completed yet, seen on one value event in the middle of a
        /// move of an organizationalRole. It does not end the wait for the entry's own class.
        /// </summary>
        private const string UnknownClass = "Unknown";

        private readonly Dictionary<string, HeldEntry> _entries = new(DN.Comparer);

        /// <summary>
        /// When <see cref="ReleaseExpired"/> next has something to do; null when nothing is held. May be early, since an
        /// entry's time is extended by each event held for it.
        /// </summary>
        public DateTimeOffset? NextCheck { get; private set; }

        /// <summary>True for an entry or value event with an empty class. A ChangePassword has no class field at all (null), and none follows.</summary>
        public static bool IsUnnamed(EdirEvent e) => e.ClassId is { Length: 0 };

        /// <summary>
        /// Notes any event of the stream, before it is dispatched: one that names its entry's class releases what is held
        /// for the entry, ahead of itself. Also those no filter takes and those made by the writer account.
        /// </summary>
        public void Observe(EdirEvent e)
        {
            if (this._entries.Count == 0 || string.IsNullOrEmpty(e.ClassId) || string.IsNullOrEmpty(e.Entry)
                || e.ClassId.Equals(UnknownClass, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (this._entries.Remove(e.Entry, out HeldEntry? entry))
            {
                Release(entry, e.ClassId);
            }
            if (this._entries.Count == 0)
            {
                this.NextCheck = null;
            }
        }

        /// <summary>Holds an event for a filter that takes it if the entry turns out to have one of the filter's classes.</summary>
        public void Add(FilterPipeline pipeline, PendingEvent e)
        {
            // A rename or move takes along what is held under the old DN.
            HeldEntry? entry = null;
            if (e.Change.PreviousDn is { } previousDn && !DN.Comparer.Equals(previousDn, e.Change.Dn))
            {
                _ = this._entries.Remove(previousDn, out entry);
            }
            if (this._entries.TryGetValue(e.Change.Dn, out HeldEntry? atDn))
            {
                atDn.Events.AddRange(entry?.Events ?? []);
                entry = atDn;
            }

            entry ??= new HeldEntry();
            entry.Events.Add((pipeline, e));
            entry.Until = e.ReceivedAt + HoldFor;
            this._entries[e.Change.Dn] = entry;
            this.NextCheck ??= entry.Until;
        }

        /// <summary>Delivers the events of entries whose class was not named in time.</summary>
        public void ReleaseExpired(DateTimeOffset now)
        {
            if (this.NextCheck is null || now < this.NextCheck)
            {
                return;
            }

            foreach ((string dn, HeldEntry entry) in this._entries.Where(h => h.Value.Until <= now).ToList())
            {
                _ = this._entries.Remove(dn);
                ReleaseUnnamed(dn, entry);
            }
            this.NextCheck = this._entries.Count == 0 ? null : this._entries.Values.Min(static h => h.Until);
        }

        /// <summary>Delivers everything held: the stream is closed, so no class will be named any more.</summary>
        public void ReleaseAll()
        {
            foreach ((string dn, HeldEntry entry) in this._entries)
            {
                ReleaseUnnamed(dn, entry);
            }
            this._entries.Clear();
            this.NextCheck = null;
        }

        private void ReleaseUnnamed(string dn, HeldEntry entry)
        {
            logger.LogWarning("eDirectory did not name the class of {Dn}; its {Count} held event(s) are delivered without matching ObjectClass", dn, entry.Events.Count);
            Release(entry, null);
        }

        private static void Release(HeldEntry entry, string? objectClass)
        {
            foreach ((FilterPipeline pipeline, PendingEvent e) in entry.Events)
            {
                if (objectClass is null)
                {
                    pipeline.Deliver(e);
                }
                else if (pipeline.TakesClass(objectClass))
                {
                    pipeline.Deliver(e with { ClassId = objectClass });
                }
            }
        }

        private sealed class HeldEntry
        {
            public List<(FilterPipeline Pipeline, PendingEvent Event)> Events { get; } = [];

            public DateTimeOffset Until { get; set; }
        }
    }
}