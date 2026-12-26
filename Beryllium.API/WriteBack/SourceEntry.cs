namespace Beryllium.API
{
    /// <summary>
    /// An entry in eDirectory that a handler changes: the event's (<see cref="SourceChanges"/>) or another
    /// (<see cref="SourceChanges.Entry"/>). The functions are named after the source operations of DirXML Script. They write
    /// nothing themselves, but add to the changes of the event, which Beryllium applies in the order of the calls when the
    /// handler is done with it. They return the same object, so calls can be chained.
    /// <para>
    /// Changes to the attributes of one entry that follow each other are written as one modify, which eDirectory applies
    /// all or none; <see cref="SourceChanges.WriteBackRecord"/> keeps a change apart. A mistake (a blank name, no values, a
    /// null value) throws <see cref="ArgumentException"/> and leaves the changes before it alone. After the event every
    /// function throws <see cref="InvalidOperationException"/>. Tasks of the event may call them at the same time.
    /// </para>
    /// </summary>
    public class SourceEntry
    {
        private string _dn;

        internal SourceEntry(RecordList records, string dn)
        {
            this.Records = records;
            this._dn = Require.NotBlank(dn, nameof(dn));
        }

        private protected RecordList Records { get; }

        /// <summary>
        /// The entry's DN: the new one after this object renamed or moved it. Another object for the same entry does not
        /// hear of that, so keep the one <see cref="SourceChanges.Entry"/> gave.
        /// </summary>
        public string Dn
        {
            get
            {
                lock (this.Records.Sync)
                {
                    return this._dn;
                }
            }
        }

        /// <summary>Adds text values (UTF-8) to an attribute. eDirectory refuses one the attribute already has.</summary>
        public SourceEntry AddAttribute(string attribute, params IEnumerable<string> values)
        {
            return Modify(AttributeModification.Add(attribute, Require.AtLeastOne(values, nameof(values))));
        }

        /// <summary>Adds binary values to an attribute. eDirectory refuses one the attribute already has.</summary>
        public SourceEntry AddAttribute(string attribute, params IEnumerable<byte[]> values)
        {
            return Modify(AttributeModification.Add(attribute, Require.AtLeastOne(values, nameof(values))));
        }

        /// <summary>
        /// Replaces all values of an attribute with these text values (UTF-8). At least one: a list that happens to be empty
        /// must not remove the attribute, which <see cref="DeleteAttribute"/> is for.
        /// </summary>
        public SourceEntry SetAttribute(string attribute, params IEnumerable<string> values)
        {
            return Modify(AttributeModification.Replace(attribute, Require.AtLeastOne(values, nameof(values))));
        }

        /// <summary>
        /// Replaces all values of an attribute with these binary values. At least one: a list that happens to be empty must
        /// not remove the attribute, which <see cref="DeleteAttribute"/> is for.
        /// </summary>
        public SourceEntry SetAttribute(string attribute, params IEnumerable<byte[]> values)
        {
            return Modify(AttributeModification.Replace(attribute, Require.AtLeastOne(values, nameof(values))));
        }

        /// <summary>Removes text values (UTF-8), at least one, from an attribute. eDirectory refuses one the attribute does not have.</summary>
        public SourceEntry DeleteAttributeValue(string attribute, params IEnumerable<string> values)
        {
            return Modify(AttributeModification.Delete(attribute, Require.AtLeastOne(values, nameof(values))));
        }

        /// <summary>Removes binary values, at least one, from an attribute. eDirectory refuses one the attribute does not have.</summary>
        public SourceEntry DeleteAttributeValue(string attribute, params IEnumerable<byte[]> values)
        {
            return Modify(AttributeModification.Delete(attribute, Require.AtLeastOne(values, nameof(values))));
        }

        /// <summary>
        /// Removes an attribute with all its values. It is written as a replace without values, not as a delete, which the
        /// server would refuse for an attribute the entry does not have, together with the changes grouped with it.
        /// </summary>
        public SourceEntry DeleteAttribute(string attribute)
        {
            return Modify(AttributeModification.Replace(attribute, Array.Empty<string>()));
        }

        /// <summary>Renames the entry; the old name is removed from it.</summary>
        /// <param name="newRdn">The new RDN, such as <c>cn=jane</c>, with a <c>,</c> in the value escaped (<c>cn=Doe\, Jane</c>).</param>
        public SourceEntry RenameObject(string newRdn)
        {
            ArgumentNullException.ThrowIfNull(newRdn);
            return Rename(newRdn, null);
        }

        /// <summary>Moves the entry under another parent; it keeps its name.</summary>
        /// <param name="newSuperior">The DN of the new parent.</param>
        public SourceEntry MoveObject(string newSuperior)
        {
            ArgumentNullException.ThrowIfNull(newSuperior);
            return Rename(null, newSuperior);
        }

        /// <summary>Moves the entry under another parent and renames it, in one operation.</summary>
        /// <param name="newSuperior">The DN of the new parent.</param>
        /// <param name="newRdn">The new RDN, as for <see cref="RenameObject"/>.</param>
        public SourceEntry MoveObject(string newSuperior, string newRdn)
        {
            ArgumentNullException.ThrowIfNull(newSuperior);
            ArgumentNullException.ThrowIfNull(newRdn);
            return Rename(newRdn, newSuperior);
        }

        /// <summary>Deletes the entry. eDirectory refuses it when the entry has subordinates.</summary>
        public void DeleteObject()
        {
            lock (this.Records.Sync)
            {
                _ = this.Records.Add(new DeleteEntry(this._dn));
            }
        }

        private SourceEntry Modify(AttributeModification modification)
        {
            lock (this.Records.Sync)
            {
                this.Records.Modify(this._dn, modification);
            }
            return this;
        }

        /// <summary>Renames, moves, or both; null keeps the RDN or the parent. The records after this one find the entry at its new DN.</summary>
        private SourceEntry Rename(string? newRdn, string? newSuperior)
        {
            lock (this.Records.Sync)
            {
                (string rdn, string? parent) = DnParts.Split(this._dn);
                RenameEntry rename = new(this._dn, newRdn ?? rdn, NewSuperior: newSuperior);
                _ = this.Records.Add(rename);
                this._dn = (newSuperior ?? parent) is { } above ? $"{rename.NewRdn},{above}" : rename.NewRdn;
            }
            return this;
        }
    }
}