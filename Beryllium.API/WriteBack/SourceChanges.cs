namespace Beryllium.API
{
    /// <summary>
    /// The records a <see cref="HandlerBase"/> collects during one event. It holds only types of this assembly: what
    /// keeps it alive after the event (a timer that captured the call's context) must not keep the handler loaded.
    /// The tasks an event method starts may use it at the same time.
    /// </summary>
    internal sealed class SourceChanges(string dn)
    {
        /// <summary>The DN that stands for the event's entry. No DN reads like this.</summary>
        public const string EventEntry = "(event entry)";

        private readonly Lock _lock = new();
        private readonly List<ChangeRecord> _records = [];
        private bool _closed;

        /// <summary>The event's entry, which a change without a DN is for: its new DN once a change renames or moves it.</summary>
        private string _dn = dn;

        /// <summary>Whether the last record may take in more changes: not one the handler built itself.</summary>
        private bool _lastIsOpen;

        /// <summary>Adds a record as it is.</summary>
        public void Add(ChangeRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            lock (this._lock)
            {
                ThrowIfClosed();
                this._records.Add(record);
                this._lastIsOpen = false;
            }
        }

        /// <summary>
        /// Changes an attribute of <paramref name="dn"/> in the last record when that is a modify of the same
        /// entry, or creates it and the change only gives it more values. DNs are compared as text: the same entry written
        /// differently only gets a record more.
        /// </summary>
        public void Modify(AttributeModification modification, string dn)
        {
            lock (this._lock)
            {
                ThrowIfClosed();
                string target = Target(dn);
                if (this._lastIsOpen && IsSame(this._records[^1].Dn, target) && Extend(this._records[^1], modification) is { } extended)
                {
                    this._records[^1] = extended;
                    return;
                }
                this._records.Add(new ModifyEntry(target, [modification]));
                this._lastIsOpen = true;
            }
        }

        /// <summary>Creates an entry, which the changes that follow may give more attributes.</summary>
        public void AddObject(string dn, string objectClass, EntryAttribute[] attributes)
        {
            ArgumentNullException.ThrowIfNull(attributes);
            AddEntry add = new(dn, [new EntryAttribute("objectClass", objectClass), .. attributes]);
            lock (this._lock)
            {
                ThrowIfClosed();
                this._records.Add(add);
                this._lastIsOpen = true;
            }
        }

        /// <summary>Deletes <paramref name="dn"/>.</summary>
        public void DeleteObject(string dn)
        {
            lock (this._lock)
            {
                ThrowIfClosed();
                this._records.Add(new DeleteEntry(Target(dn)));
                this._lastIsOpen = false;
            }
        }

        /// <summary>
        /// Renames <paramref name="dn"/>, moves it, or both; null keeps the RDN or the parent. The
        /// event's entry is known by its new DN from then on, as the records after this one find it there.
        /// </summary>
        public void Rename(string? newRdn, string? newSuperior, string dn)
        {
            lock (this._lock)
            {
                ThrowIfClosed();
                string target = Target(dn);
                (string rdn, string? parent) = DnParts.Split(target);
                RenameEntry rename = new(target, newRdn ?? rdn, NewSuperior: newSuperior);
                this._records.Add(rename);
                this._lastIsOpen = false;
                if (IsSame(target, this._dn))
                {
                    this._dn = (newSuperior ?? parent) is { } above ? $"{rename.NewRdn},{above}" : rename.NewRdn;
                }
            }
        }

        /// <summary>
        /// The record with one more change, or null when it cannot take it. A new entry takes values, but not a second set
        /// of the same attribute: that replaces the first, and an entry being added has nothing to replace.
        /// </summary>
        private static ChangeRecord? Extend(ChangeRecord record, AttributeModification modification)
        {
            return record switch
            {
                ModifyEntry modify => new ModifyEntry(modify.Dn, [.. modify.Modifications, modification]),
                AddEntry add when modification.Kind == ModificationKind.Add
                    || (modification is { Kind: ModificationKind.Replace, Values.Count: > 0 } && !add.Attributes.Any(a => IsSame(a.Name, modification.Attribute))) =>
                    new AddEntry(add.Dn, [.. add.Attributes, new EntryAttribute(modification.Attribute, modification.Values)]),
                _ => null,
            };
        }

        /// <summary>Ends the event: its records, or null when there are none. Later changes are refused, since nothing would write them.</summary>
        public HandlerResponse? Close()
        {
            lock (this._lock)
            {
                this._closed = true;
                return this._records.Count == 0 ? null : new HandlerResponse(this._records);
            }
        }

        private string Target(string dn)
        {
            return Require.NotBlank(dn, nameof(dn)) == EventEntry ? this._dn : dn;
        }

        private static bool IsSame(string name, string other)
        {
            return string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
        }

        private void ThrowIfClosed()
        {
            if (this._closed)
            {
                throw new InvalidOperationException("The event this change belongs to is finished, so it cannot be written back any more. " +
                    "Await every task the event method starts.");
            }
        }
    }
}