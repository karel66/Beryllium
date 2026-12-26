namespace Beryllium.API
{
    /// <summary>
    /// The records of one event, shared by its <see cref="SourceChanges"/> and the entries that came from it. Tasks of the
    /// event may write at the same time, and most changes are several steps (look at the last record, replace it; add a
    /// rename, take over the new DN). So the callers hold <see cref="Sync"/> around all of it, and every member needs it held.
    /// </summary>
    internal sealed class RecordList
    {
        private readonly List<ChangeRecord> _records = [];

        /// <summary>Whether the last record may take in more changes: not one the handler built itself.</summary>
        private bool _lastIsOpen;
        private bool _closed;
        private HandlerResponse? _response;

        /// <summary>Guards the records, and the DNs of the entries that write to them.</summary>
        public Lock Sync { get; } = new();

        /// <summary>Adds a record that stays as it is, and returns its place.</summary>
        public int Add(ChangeRecord record)
        {
            ThrowIfClosed();
            this._records.Add(record);
            this._lastIsOpen = false;
            return this._records.Count - 1;
        }

        /// <summary>
        /// Changes an attribute, in the last record when that is a modify of the same entry. DNs are compared as text: the
        /// same entry written differently only gets a record more.
        /// </summary>
        public void Modify(string dn, AttributeModification modification)
        {
            ThrowIfClosed();
            if (this._lastIsOpen && this._records[^1] is ModifyEntry last && IsSameName(last.Dn, dn))
            {
                this._records[^1] = new ModifyEntry(last.Dn, [.. last.Modifications, modification]);
                return;
            }
            this._records.Add(new ModifyEntry(dn, [modification]));
            this._lastIsOpen = true;
        }

        /// <summary>Gives the new entry at <paramref name="place"/> an attribute; with <paramref name="replace"/>, in place of what it had of it.</summary>
        public void Extend(int place, EntryAttribute attribute, bool replace)
        {
            ThrowIfClosed();
            AddEntry add = (AddEntry)this._records[place];
            IEnumerable<EntryAttribute> others = replace ? add.Attributes.Where(a => !IsSameName(a.Name, attribute.Name)) : add.Attributes;
            this._records[place] = new AddEntry(add.Dn, [.. others, attribute]);
        }

        /// <summary>Refuses changes from now on, since nothing would write them, and returns the records, or null when there are none.</summary>
        public HandlerResponse? Close()
        {
            if (!this._closed)
            {
                this._closed = true;
                this._response = this._records.Count == 0 ? null : new HandlerResponse(this._records);
            }
            return this._response;
        }

        /// <summary>Whether two DNs or attribute names are the same text, ignoring case.</summary>
        public static bool IsSameName(string name, string other)
        {
            return string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Refuses what comes after the event.</summary>
        public void ThrowIfClosed()
        {
            if (this._closed)
            {
                throw new InvalidOperationException("The event this change belongs to is finished, so it cannot be written back any more. " +
                    "Await every task the event method starts, and do not keep its SourceChanges.");
            }
        }
    }
}