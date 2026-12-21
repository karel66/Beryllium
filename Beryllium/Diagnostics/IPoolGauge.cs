namespace Beryllium.Diagnostics
{
    /// <summary>A connection pool whose connections <see cref="BerylliumMetrics"/> reports, tagged with its account.</summary>
    internal interface IPoolGauge
    {
        /// <summary>Open connections, busy and idle; null when the pool has no account.</summary>
        (string Account, int Busy, int Idle)? Snapshot();
    }
}