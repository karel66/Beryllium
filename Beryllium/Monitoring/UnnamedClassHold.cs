using Beryllium.Ldap;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Holds the events of an entry whose class eDirectory has not named yet, for the filters that match on
    /// <see cref="Beryllium.Options.FilterOptions.ObjectClass"/>. The CreateEntry of a new entry and the AddValue events
    /// of the values it was created with carry an empty class; the events that follow at once (cn is removed and added
    /// again, GUID is added) name it. Held events are then delivered in event order to the filters that take the class, and
    /// dropped for the others. An entry whose class is never named is delivered anyway, with a warning, rather than lose a
    /// creation. Held events are in memory only, so a crash meanwhile loses them. Times are monotonic, so a change of the
    /// system clock neither ends nor prolongs a wait. One per session, on the event reader; not thread-safe.
    /// </summary>
    internal sealed class UnnamedClassHold(ILogger logger, TimeProvider time)
    {
        /// <summary>How long after the last event held for an entry its class is waited for.</summary>
        internal static readonly TimeSpan HoldFor = TimeSpan.FromSeconds(5);

        /// <summary>The shortest <see cref="Wait"/> but zero: Task.Delay takes less than a millisecond for no wait at all.</summary>
        private static readonly TimeSpan ShortestWait = TimeSpan.FromMilliseconds(1);

        /// <summary>
        /// The class eDirectory names for an entry it has not completed yet, seen on one value event in the middle of a
        /// move of an organizationalRole. It does not end the wait for the entry's own class.
        /// </summary>
        private const string UnknownClass = "Unknown";

        private readonly Dictionary<string, HeldEntry> _entries = new(DN.Comparer);
        private int _eventCount; // held for all entries and filters together
        private long _lastNumber; // of the events held so far, in the order they arrived
        private long _oldest; // the earliest HeldAt; may be earlier than any left, since each event held for an entry renews its time

        /// <summary>
        /// Most events held at once, each counted once per filter. Beyond it, the entries waiting longest are delivered
        /// early, until half of it is left: a stream that names no classes must not fill the memory.
        /// </summary>
        internal int MaxEvents { get; init; } = 10_000;

        /// <summary>
        /// How long until <see cref="ReleaseExpired"/> next has something to do, from zero to <see cref="HoldFor"/>; null
        /// when nothing is held.
        /// </summary>
        public TimeSpan? Wait
        {
            get
            {
                if (this._entries.Count == 0)
                {
                    return null;
                }
                TimeSpan left = HoldFor - time.GetElapsedTime(this._oldest);
                if (left <= TimeSpan.Zero)
                {
                    return TimeSpan.Zero;
                }
                return left < ShortestWait ? ShortestWait : left;
            }
        }

        /// <summary>True for an entry or value event with an empty class. A ChangePassword has no class field at all (null), and none follows.</summary>
        public static bool IsUnnamed(EdirEvent e) => e.ClassId is { Length: 0 };

        /// <summary>
        /// Notes any event of the stream, before it is dispatched: one that names its entry's class releases what is held
        /// for the entry, ahead of itself. A rename or move joins what is held under the old DN and the new one, and one
        /// that names no class leaves it held under the new DN, where the class will be named. Also those no filter takes
        /// and those made by the writer account.
        /// </summary>
        public void Observe(EdirEvent e)
        {
            if (this._entries.Count == 0 || string.IsNullOrEmpty(e.Entry))
            {
                return;
            }

            string dn = e.Entry;
            if (EventClassifier.NewDn(e) is { } newDn && !DN.Comparer.Equals(newDn, dn))
            {
                Rename(dn, newDn);
                dn = newDn;
            }

            if (string.IsNullOrEmpty(e.ClassId) || e.ClassId.Equals(UnknownClass, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (Take(dn) is { } entry)
            {
                Release(entry, e.ClassId);
            }
        }

        /// <summary>Holds an event for a filter that takes it if the entry turns out to have one of the filter's classes.</summary>
        public void Add(FilterPipeline pipeline, PendingEvent e)
        {
            if (!this._entries.TryGetValue(e.Change.Dn, out HeldEntry? entry))
            {
                entry = new HeldEntry();
                this._entries[e.Change.Dn] = entry;
            }
            entry.Events.Add((pipeline, e, ++this._lastNumber));
            entry.HeldAt = time.GetTimestamp();
            if (this._eventCount++ == 0)
            {
                this._oldest = entry.HeldAt; // later ones are never earlier
            }

            if (this._eventCount > this.MaxEvents)
            {
                ReleaseOldest(this.MaxEvents / 2);
            }
        }

        /// <summary>Delivers the events of entries whose class was not named in time.</summary>
        public void ReleaseExpired()
        {
            if (this.Wait != TimeSpan.Zero)
            {
                return;
            }

            long now = time.GetTimestamp();
            foreach ((string dn, HeldEntry entry) in this._entries.Where(h => time.GetElapsedTime(h.Value.HeldAt, now) >= HoldFor).ToList())
            {
                _ = Take(dn);
                ReleaseUnnamed(dn, entry, "in time");
            }
            FindOldest();
        }

        /// <summary>Delivers everything held: the stream is closed, so no class will be named any more.</summary>
        public void ReleaseAll()
        {
            foreach ((string dn, HeldEntry entry) in this._entries.ToList())
            {
                _ = Take(dn);
                ReleaseUnnamed(dn, entry, "before the event stream closed");
            }
        }

        private void ReleaseOldest(int eventsToKeep)
        {
            foreach ((string dn, HeldEntry entry) in this._entries.OrderBy(static h => h.Value.HeldAt).ToList())
            {
                if (this._eventCount <= eventsToKeep)
                {
                    break;
                }
                _ = Take(dn);
                ReleaseUnnamed(dn, entry, "before too many events were waiting");
            }
            FindOldest();
        }

        private void FindOldest()
        {
            if (this._entries.Count > 0)
            {
                this._oldest = this._entries.Values.Min(static h => h.HeldAt);
            }
        }

        /// <summary>
        /// Moves what is held for an entry to its new DN. In a move, values are reported under the new DN before the event
        /// that names both, so some may be held there already: the two are joined in the order they arrived.
        /// </summary>
        private void Rename(string dn, string newDn)
        {
            if (!this._entries.Remove(dn, out HeldEntry? entry))
            {
                return;
            }
            if (this._entries.TryGetValue(newDn, out HeldEntry? atNewDn))
            {
                entry.Events.AddRange(atNewDn.Events);
                entry.Events.Sort(static (a, b) => a.Number.CompareTo(b.Number));
                entry.HeldAt = Math.Max(entry.HeldAt, atNewDn.HeldAt);
            }
            this._entries[newDn] = entry;
        }

        /// <summary>What is held for an entry, no longer held; null when nothing is.</summary>
        private HeldEntry? Take(string dn)
        {
            if (!this._entries.Remove(dn, out HeldEntry? entry))
            {
                return null;
            }
            this._eventCount -= entry.Events.Count;
            return entry;
        }

        /// <param name="until">What the class was not named before, for the warning.</param>
        private void ReleaseUnnamed(string dn, HeldEntry entry, string until)
        {
            // One warning per filter, tagged with its name, so that it reaches the filter's trace file.
            foreach (IGrouping<string, (FilterPipeline, PendingEvent, long)> held in entry.Events.GroupBy(static h => h.Pipeline.Name))
            {
                logger.LogWarning("[{Filter}] eDirectory did not name the class of {Dn} {Until}; its {Count} held event(s) are delivered without matching ObjectClass",
                    held.Key, dn, until, held.Count());
            }
            Release(entry, null);
        }

        private static void Release(HeldEntry entry, string? objectClass)
        {
            foreach ((FilterPipeline pipeline, PendingEvent e, _) in entry.Events)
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
            public List<(FilterPipeline Pipeline, PendingEvent Event, long Number)> Events { get; } = [];

            /// <summary>TimeProvider.GetTimestamp of the last event held.</summary>
            public long HeldAt { get; set; }
        }
    }
}