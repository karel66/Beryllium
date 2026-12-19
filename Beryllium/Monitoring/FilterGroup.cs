using Beryllium.API;
using Beryllium.Diagnostics;
using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring;

/// <summary>
/// One filter in the pipeline: its LDAP filter (checked by the shared <see cref="CheckStage"/>) and its delivery
/// workers (lanes, <see cref="MonitoredSearch.Workers"/>), which share its handler and its events in pending.db.
/// Each event goes to the lane chosen by its entry's DN, so changes to one entry are handled one at a time and in
/// event order, while changes to different entries run in parallel. A rename or move goes to the lane of the new DN,
/// where the entry's later changes go too; changes still queued under the old DN may run alongside it.
/// With one lane this is exactly one <see cref="FilterWorker"/>.
/// </summary>
internal sealed class FilterGroup : IQueueGauge
{
    private const string MatchAllFilter = "(objectClass=*)";

    private readonly MonitoredSearch _filter;
    private readonly HashSet<string>? _monitored; // null: every attribute
    private readonly FilterWorker[] _lanes;
    private readonly ILogger _logger;
    private bool _spoolFailing;

    /// <param name="lanes">The filter's workers, lane 0 first; all share the filter, handler and spool.</param>
    public FilterGroup(MonitoredSearch filter, IReadOnlyList<FilterWorker> lanes, EventSpool? spool, ILogger? logger = null)
    {
        if (lanes.Count == 0)
        {
            throw new ArgumentException("A filter needs at least one worker.", nameof(lanes));
        }

        Name = filter.Name;
        _filter = filter;
        _monitored = filter.Attributes.Count == 0 || filter.Attributes.Contains("*")
            ? null
            : new HashSet<string>(filter.Attributes, StringComparer.OrdinalIgnoreCase);
        MatchAll = string.IsNullOrWhiteSpace(filter.Filter) || filter.Filter.Trim().Equals(MatchAllFilter, StringComparison.OrdinalIgnoreCase);
        LdapFilter = MatchAll ? MatchAllFilter : filter.Filter;
        _lanes = [.. lanes];
        Spool = spool;
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    public string Name { get; }

    /// <summary>The LDAP filter an entry must match.</summary>
    public string LdapFilter { get; }

    /// <summary>The filter matches every entry, so only value events need a check (does the entry still exist).</summary>
    public bool MatchAll { get; }

    public EventSpool? Spool { get; }

    public IReadOnlyList<FilterWorker> Lanes => _lanes;

    /// <summary>Events waiting in memory for delivery, in all lanes.</summary>
    public int Pending => _lanes.Sum(static l => l.Pending);

    /// <summary>Cheap checks done on the reader side: base DN and scope, change type and attribute.</summary>
    public bool Accepts(ClassifiedEvent change) =>
        (DN.IsInScope(change.Dn, _filter.BaseDn, _filter.Scope)
         || change.PreviousDn is not null && DN.IsInScope(change.PreviousDn, _filter.BaseDn, _filter.Scope))
        && _filter.ChangeTypes.HasFlag(ToFlag(change.ChangeType))
        && (change.Attribute is null || _monitored is null || _monitored.Contains(change.Attribute.Attribute));

    private static ChangeTypes ToFlag(DirectoryChangeType type) => type switch
    {
        DirectoryChangeType.Add => ChangeTypes.Add,
        DirectoryChangeType.Delete => ChangeTypes.Delete,
        DirectoryChangeType.ModDn => ChangeTypes.ModDn,
        DirectoryChangeType.PasswordChange => ChangeTypes.PasswordChange,
        DirectoryChangeType.Other => ChangeTypes.Other,
        _ => ChangeTypes.Modify,
    };

    /// <summary>Delivers a change without a filter check (it is taken as matching): saves and queues it on its entry's lane.</summary>
    public void Post(EdirEvent e, ClassifiedEvent change) => Deliver(PendingEvent.From(e, change, DateTimeOffset.UtcNow));

    /// <summary>An event passed the filter check: saved (as checked) and queued on its entry's lane.</summary>
    public void Deliver(PendingEvent e) => _lanes[LaneOf(e.Change.Dn, _lanes.Length)].Post(e);

    /// <summary>An event did not pass the filter check: forgotten (its file deleted if it was read back from disk).</summary>
    public void Discard(PendingEvent e) => Spool?.Remove(e);

    /// <summary>
    /// Saves an event that has not been checked yet, so it is checked when read back. Returns it with its place on disk,
    /// or unchanged (not on disk) when there is no spool or the disk cannot be written (logged).
    /// </summary>
    public PendingEvent SaveUnchecked(PendingEvent e)
    {
        if (Spool is null || e.Sequence > 0)
        {
            return e;
        }

        try
        {
            e = Spool.Add(e with { Checked = false });
            _spoolFailing = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_spoolFailing)
            {
                _logger.LogError(ex, "[{Filter}] Cannot save events to {Path}; events not checked yet are lost", Name, Spool.Path);
            }

            _spoolFailing = true;
        }
        return e;
    }

    /// <summary>
    /// Saves events not checked yet, like <see cref="SaveUnchecked(PendingEvent)"/>, but without waiting for each one:
    /// they go to the spool's writer together and are committed in batches, so thousands cost a few flushes rather than
    /// one each. A session's leftovers are saved this way when it ends, which must finish within the host's shutdown
    /// timeout. Returns how many are on disk (those saved before count too).
    /// </summary>
    public int SaveUnchecked(IReadOnlyCollection<PendingEvent> events)
    {
        if (Spool is null)
        {
            return 0;
        }

        int saved = 0;
        Exception? error = null;
        foreach (var e in events)
        {
            if (e.Sequence > 0)
            {
                saved++;
                continue;
            }

            // The callbacks run on the writer thread; Flush below waits for them.
            Spool.Add(e with { Checked = false }, _ => Interlocked.Increment(ref saved),
                ex => Interlocked.CompareExchange(ref error, ex, null));
        }

        Spool.Flush();
        if (error is not null)
        {
            if (!_spoolFailing)
            {
                _logger.LogError(error, "[{Filter}] Cannot save events to {Path}; events not checked yet are lost", Name, Spool.Path);
            }

            _spoolFailing = true;
        }
        else if (saved > 0)
        {
            _spoolFailing = false;
        }

        return saved;
    }

    /// <summary>
    /// Queues the events left in the spool by an earlier session or run, in the order they were saved, ahead of new ones.
    /// All go through <paramref name="checks"/>, where those checked before are not checked again: queued straight on
    /// their lanes they would overtake an entry's earlier events still waiting for their check. Without
    /// <paramref name="checks"/>, all are taken as checked. Call before starting the lanes and checkers. Returns how many
    /// there were.
    /// </summary>
    public int RestorePending(CheckStage? checks = null)
    {
        if (Spool is null)
        {
            return 0;
        }

        var pending = Spool.Load();
        foreach (var e in pending)
        {
            if (checks is null)
            {
                _lanes[LaneOf(e.Change.Dn, _lanes.Length)].RestorePending([e]);
            }
            else
            {
                checks.Restore(this, e);
            }
        }
        return pending.Count;
    }

    /// <summary>
    /// The lane for an entry: a hash of its normalized DN that is the same in every run (FNV-1a), so events replayed
    /// after a restart go to the same lane as the entry's new ones.
    /// </summary>
    internal static int LaneOf(string dn, int lanes)
    {
        if (lanes <= 1)
        {
            return 0;
        }

        uint hash = 2166136261;
        foreach (char c in DN.Normalize(dn))
        {
            hash = (hash ^ c) * 16777619;
        }
        return (int)(hash % (uint)lanes);
    }
}