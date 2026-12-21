using Beryllium.Ldap;
using Beryllium.Monitoring;

namespace Beryllium.Tests
{
    /// <summary>
    /// Shortcuts into the delivery side of the pipeline, without the filter check: the service always goes through
    /// <see cref="CheckStage"/>, but tests of the workers and the spool do not need it.
    /// </summary>
    internal static class PipelineShortcuts
    {
        /// <summary>Queues a change on the worker as if it had passed its filter check, saving it first.</summary>
        public static void Post(this FilterWorker worker, EdirEvent e, ClassifiedEvent change) =>
            worker.Post(PendingEvent.From(e, change, DateTimeOffset.UtcNow));

        /// <summary>Delivers a change on its entry's lane as if it had passed its filter check, saving it first.</summary>
        public static void Post(this FilterPipeline pipeline, EdirEvent e, ClassifiedEvent change) =>
            pipeline.Deliver(PendingEvent.From(e, change, DateTimeOffset.UtcNow));

        /// <summary>
        /// Queues the events in <paramref name="spool"/> on the worker, in the order they were saved, as if they had passed
        /// their filter check. Call before starting the worker. Returns how many there were.
        /// </summary>
        public static int RestorePending(this FilterWorker worker, EventSpool spool)
        {
            List<PendingEvent> pending = spool.Load();
            foreach (PendingEvent e in pending)
            {
                worker.Post(e);
            }

            spool.Flush(); // queued on the writer thread: on the worker once this returns
            return pending.Count;
        }

        /// <summary>Like <see cref="RestorePending(FilterWorker, EventSpool)"/>, onto the pipeline's lanes.</summary>
        public static int RestorePending(this FilterPipeline pipeline)
        {
            List<PendingEvent> pending = pipeline.Spool!.Load();
            foreach (PendingEvent e in pending)
            {
                pipeline.Deliver(e);
            }

            pipeline.Spool.Flush();
            return pending.Count;
        }
    }
}