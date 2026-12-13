using Beryllium.Ldap;
using Beryllium.Options;

namespace Beryllium.Monitoring;

/// <summary>
/// A filter's workers (lanes, <see cref="MonitoredSearch.Workers"/>), sharing its handler and pending-events folder.
/// Each event goes to the lane chosen by its entry's DN, so changes to one entry are handled one at a time and in
/// event order, while changes to different entries run in parallel. A rename or move goes to the lane of the new DN,
/// where the entry's later changes go too; changes still queued under the old DN may run alongside it.
/// With one lane this is exactly one <see cref="FilterWorker"/>.
/// </summary>
internal sealed class FilterGroup
{
    private readonly FilterWorker[] _lanes;
    private readonly EventSpool? _spool;

    /// <param name="lanes">The filter's workers, lane 0 first; all share the filter, handler and spool.</param>
    public FilterGroup(string name, IReadOnlyList<FilterWorker> lanes, EventSpool? spool)
    {
        if (lanes.Count == 0)
            throw new ArgumentException("A filter needs at least one worker.", nameof(lanes));
        Name = name;
        _lanes = [.. lanes];
        _spool = spool;
    }

    public string Name { get; }

    public IReadOnlyList<FilterWorker> Lanes => _lanes;

    /// <summary>Base DN, scope, change type and attribute checks (the same for every lane).</summary>
    public bool Accepts(ClassifiedEvent change) => _lanes[0].Accepts(change);

    /// <summary>True when the change was made by the filter's own account (loopback prevention).</summary>
    public bool IsOwnChange(string? perpetrator) => _lanes[0].IsOwnChange(perpetrator);

    /// <summary>Saves and queues the event on its entry's lane. Runs on the event reader.</summary>
    public void Post(EdirEvent e, ClassifiedEvent change) => _lanes[LaneOf(change.Dn, _lanes.Length)].Post(e, change);

    /// <summary>
    /// Queues the events left in the spool by an earlier session or run, each on its entry's lane and in the order they
    /// were saved, ahead of new ones. Call before starting the lanes. Returns how many there were.
    /// </summary>
    public int RestorePending()
    {
        if (_spool is null)
            return 0;
        var pending = _spool.Load();
        if (_lanes.Length == 1)
            _lanes[0].RestorePending(pending);
        else
            foreach (var lane in pending.GroupBy(e => LaneOf(e.Change.Dn, _lanes.Length)))
                _lanes[lane.Key].RestorePending(lane);
        return pending.Count;
    }

    /// <summary>
    /// The lane for an entry: a hash of its normalized DN that is the same in every run (FNV-1a), so events replayed
    /// after a restart go to the same lane as the entry's new ones.
    /// </summary>
    internal static int LaneOf(string dn, int lanes)
    {
        if (lanes <= 1)
            return 0;
        uint hash = 2166136261;
        foreach (char c in DN.Normalize(dn))
        {
            hash = (hash ^ c) * 16777619;
        }
        return (int)(hash % (uint)lanes);
    }
}
