namespace Beryllium.API
{
    /// <summary>
    /// The changes a handler makes to eDirectory while it handles one event. It is the event's entry itself, whose
    /// functions it has (<see cref="SourceEntry"/>), and gives the others with <see cref="Entry"/> and
    /// <see cref="AddObject"/>. <c>NullDriverBase</c> in Beryllium.Drivers hands one to each event method; a handler that implements
    /// <see cref="IDirectoryChangeHandler"/> itself makes one per event and returns <see cref="Close"/>.
    /// </summary>
    public sealed class SourceChanges : SourceEntry
    {
        /// <param name="dn">The DN of the event's entry, <see cref="DirectoryChangeEvent.Dn"/>.</param>
        /// <exception cref="ArgumentException">The DN is blank.</exception>
        public SourceChanges(string dn)
            : base(new RecordList(), dn)
        {
        }

        /// <summary>
        /// Another entry to change. A null or blank DN is refused: a setting or attribute that is missing must not decide which
        /// entry is changed. The event's own DN, as text, gives the event's entry itself, so that both know of a rename.
        /// </summary>
        public SourceEntry Entry(string dn)
        {
            SourceEntry entry = new(this.Records, dn);
            lock (this.Records.Sync)
            {
                this.Records.ThrowIfClosed();
                return RecordList.IsSameName(dn, this.Dn) ? this : entry;
            }
        }

        /// <summary>Creates an entry; give it its other attributes on the object returned.</summary>
        /// <param name="dn">The new entry's DN.</param>
        /// <param name="objectClass">Its class.</param>
        public NewSourceEntry AddObject(string dn, string objectClass)
        {
            AddEntry add = new(dn, [new EntryAttribute("objectClass", Require.NotBlank(objectClass, nameof(objectClass)))]);
            lock (this.Records.Sync)
            {
                return new NewSourceEntry(this.Records, this.Records.Add(add), dn);
            }
        }

        /// <summary>
        /// Writes back a record as it is, for what the other functions do not cover. It is never put together with the
        /// changes before or after it, so one can fail without the other. A <see cref="RenameEntry"/> given here does not
        /// change the <see cref="SourceEntry.Dn"/> of any object.
        /// </summary>
        public SourceChanges WriteBackRecord(ChangeRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            lock (this.Records.Sync)
            {
                _ = this.Records.Add(record);
            }
            return this;
        }

        /// <summary>
        /// Ends the event and returns its changes for <see cref="IDirectoryChangeHandler.HandleAsync"/> to return, or null when
        /// there are none. Changes made later are refused, since nothing would write them. Called again, it returns the same.
        /// </summary>
        public HandlerResponse? Close()
        {
            lock (this.Records.Sync)
            {
                return this.Records.Close();
            }
        }
    }
}