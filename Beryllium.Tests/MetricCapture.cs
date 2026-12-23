using System.Diagnostics.Metrics;

using Beryllium.Diagnostics;

namespace Beryllium.Tests
{
    /// <summary>Listens to one <see cref="BerylliumMetrics"/> instance (not to other tests' meters of the same name).</summary>
    internal sealed class MetricCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Name, double Value, Dictionary<string, object?> Tags)> _recorded = [];
        private List<(string Name, double Value, Dictionary<string, object?> Tags)>? _observed;

        public MetricCapture(BerylliumMetrics metrics)
        {
            this._listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, metrics.Meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            this._listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Add(i, v, tags));
            this._listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
            this._listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
            this._listener.Start();
        }

        private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            (string Name, double value, Dictionary<string, object?>) entry = (instrument.Name, value, tags.ToArray().ToDictionary(t => t.Key, t => t.Value));
            lock (this._recorded)
            {
                if (instrument.IsObservable)
                {
                    this._observed?.Add(entry);
                }
                else
                {
                    this._recorded.Add(entry); // also while observing: other threads go on recording
                }
            }
        }

        /// <summary>Counter and histogram measurements recorded so far.</summary>
        public List<(double Value, Dictionary<string, object?> Tags)> Recorded(string name)
        {
            lock (this._recorded)
            {
                return [.. this._recorded.Where(r => r.Name == name).Select(r => (r.Value, r.Tags))];
            }
        }

        /// <summary>Sum of a counter's measurements whose tags include the given ones.</summary>
        public double Sum(string name, params (string Key, object? Value)[] tags) =>
            Recorded(name).Where(r => tags.All(t => Equals(r.Tags.GetValueOrDefault(t.Key), t.Value))).Sum(r => r.Value);

        /// <summary>What the observable instruments report now: one value per instrument and tag set.</summary>
        public List<(double Value, Dictionary<string, object?> Tags)> Observe(string name)
        {
            List<(string Name, double Value, Dictionary<string, object?> Tags)> observed = [];
            lock (this._recorded)
            {
                this._observed = observed;
            }

            try { this._listener.RecordObservableInstruments(); }
            finally
            {
                lock (this._recorded)
                {
                    this._observed = null;
                }
            }
            return [.. observed.Where(o => o.Name == name).Select(o => (o.Value, o.Tags))];
        }

        /// <summary>The single value an observable instrument reports for a tag (or without tags), or null if none.</summary>
        public double? Value(string name, string? tag = null, object? tagValue = null)
        {
            List<(double Value, Dictionary<string, object?> Tags)> matches = [.. Observe(name).Where(o => tag is null || Equals(o.Tags.GetValueOrDefault(tag), tagValue))];
            return matches.Count == 0 ? null : Assert.Single(matches).Value;
        }

        public void Dispose() => this._listener.Dispose();
    }
}