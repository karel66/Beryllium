using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// Decides which filters get an event. It maps each event to a change once (<see cref="EventClassifier"/>) and hands it
    /// to every filter whose base DN, scope, object classes, attributes and change types match. All of these are matched on
    /// what the events themselves carry; the directory is not searched. The first events of a new entry do not name its
    /// class, so for a filter with object classes they wait for one that does (<see cref="UnnamedClassHold"/>).
    /// One for as long as the monitor runs, called on the event reader; not thread-safe.
    /// </summary>
    internal sealed class EventDispatcher(BerylliumOptions options, IReadOnlyList<FilterPipeline> pipelines, ILogger logger, TimeProvider time,
        BerylliumMetrics? metrics = null)
    {
        private readonly HashSet<string> _ignored = new(options.EffectiveIgnoredAttributes, StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _passwordAttributes = options.PasswordAttributeSet();

        /// <summary>The classes the filters list; null: a filter takes every class.</summary>
        private readonly HashSet<string>? _classes = options.Drivers.Any(static f => f.Filter.ObjectClass.Count == 0)
            ? null
            : new HashSet<string>(options.Drivers.SelectMany(static f => f.Filter.ObjectClass), StringComparer.OrdinalIgnoreCase);

        private readonly string? _writerDn = options.WriterDn is { } writerDn ? DN.Normalize(writerDn) : null;
        private DeleteTracker _deletes = new(time);
        private UnnamedClassHold _hold = new(logger, time);
        private bool _warnedAboutDnFormat;

        /// <summary>How long until <see cref="ReleaseExpired"/> next has something to do; null when no event is held.</summary>
        public TimeSpan? HoldWait => this._hold.Wait;

        /// <summary>Forgets what the last stream showed: a deleted entry may have been created again during the gap.</summary>
        public void StartSession()
        {
            this._deletes = new DeleteTracker(time);
            this._hold = new UnnamedClassHold(logger, time);
        }

        /// <summary>Delivers the held events of entries whose class was not named in time.</summary>
        public void ReleaseExpired()
        {
            this._hold.ReleaseExpired();
        }

        /// <summary>Delivers every held event: the stream is closed, so no class will be named any more.</summary>
        public void EndSession()
        {
            this._hold.ReleaseAll();
        }

        /// <summary>
        /// True when the change was made by the writer account (<paramref name="writerDn"/>, normalized), so it is reported to
        /// no filter: no handler reacts to a write-back, its own or another's (loopback prevention). DNs are compared
        /// case-insensitively, ignoring spaces around ',', '=' and '+'.
        /// </summary>
        internal static bool IsWriterChange(string? writerDn, string? perpetrator) =>
            writerDn is not null && !string.IsNullOrEmpty(perpetrator) && DN.Normalize(perpetrator) == writerDn;

        /// <summary>Maps an event once and hands it to every filter it concerns.</summary>
        public void Dispatch(EdirEvent e)
        {
            metrics?.EventRead();
            logger.LogDebug("Event {Type} {Entry} attr={Attribute} newDn={NewDn} class={Class} by {Perpetrator}",
                e.TypeName, e.Entry, e.Attribute, e.NewDn, e.ClassId, e.Perpetrator);

            this._hold.Observe(e); // before any check: an event that is not reported may still name the entry's class

            // Most events of a busy server are about entries no filter wants. One that names no class goes on: a new entry's
            // first events, or a password change.
            if (!string.IsNullOrEmpty(e.ClassId) && this._classes?.Contains(e.ClassId) == false)
            {
                return;
            }

            if (!this._warnedAboutDnFormat && !string.IsNullOrEmpty(e.Entry) && !DN.LooksLikeLdapDn(e.Entry))
            {
                this._warnedAboutDnFormat = true;
                logger.LogWarning("eDirectory reported a name that is not an LDAP DN ({Entry}); base DN matching will not work for such events", e.Entry);
            }

            ClassifiedEvent? change = EventClassifier.Classify(e, this._passwordAttributes);
            if (change is null)
            {
                return;
            }

            // Every event counts here, also those no filter takes (or made by the writer): any of them may show that a
            // deleted entry exists again. Those skipped above for their class do not matter: a CreateEntry names none, and
            // the later value removals of an entry of such a class are skipped too.
            DateTimeOffset receivedAt = time.GetUtcNow();
            if (this._deletes.IsRemovalAfterDelete(e.EventType, change))
            {
                return; // the delete or move itself is reported
            }

            if (change.Attribute is not null && this._ignored.Contains(change.Attribute.Attribute))
            {
                return;
            }

            if (IsWriterChange(this._writerDn, e.Perpetrator))
            {
                logger.LogDebug("{Type} on {Dn} skipped: made by the writer account", e.TypeName, change.Dn);
                return;
            }

            foreach (FilterPipeline pipeline in pipelines)
            {
                if (pipeline.MatchesOnClass && UnnamedClassHold.IsUnnamed(e))
                {
                    if (pipeline.AcceptsAnyClass(change))
                    {
                        this._hold.Add(pipeline, PendingEvent.From(e, change, receivedAt));
                    }
                }
                else if (pipeline.Accepts(change, e.ClassId))
                {
                    pipeline.Deliver(PendingEvent.From(e, change, receivedAt));
                }
            }
        }
    }
}