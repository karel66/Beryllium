namespace Beryllium.Diagnostics
{
    /// <summary>
    /// A queue whose depth <see cref="BerylliumMetrics"/> reports: a filter checker, or a filter's delivery workers.
    /// Defined here, and implemented by the pipeline, so the metrics do not depend on the pipeline's types.
    /// </summary>
    internal interface IQueueGauge
    {
        /// <summary>The tag value: the checker's or the filter's name.</summary>
        string Name { get; }

        /// <summary>Events waiting now. May throw <see cref="ObjectDisposedException"/> once the queue is gone.</summary>
        int Pending { get; }
    }

    /// <summary>A connection pool whose connections <see cref="BerylliumMetrics"/> reports, per account.</summary>
    internal interface IPoolGauge
    {
        IReadOnlyList<(string Account, int Busy, int Idle)> Snapshot();
    }
}