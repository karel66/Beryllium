namespace Beryllium.Diagnostics
{
    /// <summary>
    /// A queue whose depth <see cref="BerylliumMetrics"/> reports: a filter's delivery workers.
    /// Defined here, and implemented by the pipeline, so the metrics do not depend on the pipeline's types.
    /// </summary>
    internal interface IQueueGauge
    {
        /// <summary>The tag value: the filter's name.</summary>
        string Name { get; }

        /// <summary>Events waiting now.</summary>
        int Pending { get; }
    }
}