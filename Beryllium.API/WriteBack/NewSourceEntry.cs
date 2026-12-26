namespace Beryllium.API
{
    /// <summary>
    /// An entry that <see cref="SourceChanges.AddObject"/> creates. It can get attributes, such as those its class
    /// requires, until the event ends; it is created with all of them, where <c>AddObject</c> was called. What
    /// <see cref="SourceEntry"/> says of mistakes, the end of the event and parallel tasks holds here too.
    /// </summary>
    public sealed class NewSourceEntry
    {
        private readonly RecordList _records;
        private readonly int _place;

        internal NewSourceEntry(RecordList records, int place, string dn)
        {
            this._records = records;
            this._place = place;
            this.Dn = dn;
        }

        /// <summary>The DN it is created with.</summary>
        public string Dn { get; }

        /// <summary>Adds text values (UTF-8) to an attribute, to those it was given before.</summary>
        public NewSourceEntry AddAttribute(string attribute, params IEnumerable<string> values)
        {
            return Extend(new EntryAttribute(attribute, Require.AtLeastOne(values, nameof(values))), replace: false);
        }

        /// <summary>Adds binary values to an attribute, to those it was given before.</summary>
        public NewSourceEntry AddAttribute(string attribute, params IEnumerable<byte[]> values)
        {
            return Extend(new EntryAttribute(attribute, Require.AtLeastOne(values, nameof(values))), replace: false);
        }

        /// <summary>Gives an attribute these text values (UTF-8), at least one, in place of those it was given before.</summary>
        public NewSourceEntry SetAttribute(string attribute, params IEnumerable<string> values)
        {
            return Extend(new EntryAttribute(attribute, Require.AtLeastOne(values, nameof(values))), replace: true);
        }

        /// <summary>Gives an attribute these binary values, at least one, in place of those it was given before.</summary>
        public NewSourceEntry SetAttribute(string attribute, params IEnumerable<byte[]> values)
        {
            return Extend(new EntryAttribute(attribute, Require.AtLeastOne(values, nameof(values))), replace: true);
        }

        private NewSourceEntry Extend(EntryAttribute attribute, bool replace)
        {
            lock (this._records.Sync)
            {
                this._records.Extend(this._place, attribute, replace);
            }
            return this;
        }
    }
}