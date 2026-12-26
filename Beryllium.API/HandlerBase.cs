namespace Beryllium.API
{
    /// <summary>
    /// A base for handlers: override the method of each event type to act on (the others do nothing), and call the
    /// <c>...Source...</c> functions to change eDirectory, named after the source operations of DirXML Script. What
    /// <see cref="IDirectoryChangeHandler"/> says of a handler's constructor, parallel calls and disposal holds here too.
    /// <para>
    /// The functions write nothing themselves. They collect change records, which Beryllium applies in the order of the
    /// calls, as the WriterAccount, after the event method is done; so a handler does not see whether a write
    /// succeeded, and an event method that throws writes nothing.
    /// </para>
    /// <para>
    /// Changes to the attributes of one entry that follow each other are written as one modify, which eDirectory applies
    /// all or none. <see cref="WriteBackRecord"/> keeps a change apart.
    /// </para>
    /// <para>
    /// Each call belongs to the event being handled, also when a filter's workers call the handler for several at once.
    /// So the functions work only within an event method and the tasks it awaits; elsewhere (the constructor, a timer,
    /// a task that outlives the event) they throw <see cref="InvalidOperationException"/>.
    /// </para>
    /// </summary>
    public abstract class HandlerBase : IDirectoryChangeHandler
    {
        /// <summary>
        /// Stands for the entry the event is about, as the <c>dn</c> of the functions; it is what they use when none is
        /// given. A null or blank <c>dn</c> is refused instead: a setting or attribute that is missing must not make the
        /// event's entry the one that is changed or deleted.
        /// </summary>
        protected const string EventEntry = SourceChanges.EventEntry;

        /// <summary>The changes of the event being handled. It follows the event method and its tasks, so parallel events do not mix.</summary>
        private readonly AsyncLocal<SourceChanges?> _changes = new();

        /// <summary>
        /// Calls the method for the type of <paramref name="change"/> and returns the changes it collected, or null when
        /// there are none. Beryllium calls this; a handler overrides the event methods.
        /// </summary>
        public async Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(change);
            SourceChanges changes = new(change.Dn);
            this._changes.Value = changes; // ends with this method: an async method gives its caller the old context back
            try
            {
                await (change.ChangeType switch
                {
                    DirectoryChangeType.Add => OnAdd(change, cancellationToken),
                    DirectoryChangeType.Modify => OnModify(change, cancellationToken),
                    DirectoryChangeType.Delete => OnDelete(change, cancellationToken),
                    DirectoryChangeType.ModDn => OnModDn(change, cancellationToken),
                    DirectoryChangeType.PasswordChange => OnPasswordChange(change, cancellationToken),
                    _ => OnOther(change, cancellationToken),
                });
            }
            catch
            {
                _ = changes.Close(); // a task still running must hear that its changes are not written
                throw;
            }
            return changes.Close();
        }

        /// <summary>The entry was created. It has all its attributes by now; read them with <see cref="IDirectoryReader"/>.</summary>
        protected virtual Task OnAdd(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>A value of an attribute was added or removed (see <see cref="DirectoryChangeEvent.AttributeChanges"/>).</summary>
        protected virtual Task OnModify(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>The entry was deleted. The functions then need the DN of another entry: eDirectory refuses changes to this one.</summary>
        protected virtual Task OnDelete(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>The entry was renamed or moved, from <see cref="DirectoryChangeEvent.PreviousDn"/> to <see cref="DirectoryChangeEvent.Dn"/>.</summary>
        protected virtual Task OnModDn(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>The entry's password was changed. The password itself is never reported.</summary>
        protected virtual Task OnPasswordChange(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>Any other event the filter is configured for (see <see cref="DirectoryChangeEvent.EventType"/>).</summary>
        protected virtual Task OnOther(DirectoryChangeEvent change, CancellationToken cancellationToken) => Task.CompletedTask;

        /// <summary>Adds a value to an attribute. eDirectory refuses one the attribute already has. The value is text (UTF-8).</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="value">The value.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void AddSourceAttributeValue(string attribute, string value, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Add(attribute, value), dn);
        }

        /// <summary>Adds a value to an attribute. eDirectory refuses one the attribute already has. The value is binary.</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="value">The value.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void AddSourceAttributeValue(string attribute, byte[] value, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Add(attribute, [value]), dn);
        }

        /// <summary>Replaces all values of an attribute with this one. The value is text (UTF-8).</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="value">The value.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void SetSourceAttributeValue(string attribute, string value, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Replace(attribute, value), dn);
        }

        /// <summary>Replaces all values of an attribute with this one. The value is binary.</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="value">The value.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void SetSourceAttributeValue(string attribute, byte[] value, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Replace(attribute, [value]), dn);
        }

        /// <summary>Removes one value of an attribute. eDirectory refuses it when the attribute does not have the value. The value is text (UTF-8).</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="value">The value.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void DeleteSourceAttributeValue(string attribute, string value, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Delete(attribute, value), dn);
        }

        /// <summary>Removes one value of an attribute. eDirectory refuses it when the attribute does not have the value. The value is binary.</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="value">The value.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void DeleteSourceAttributeValue(string attribute, byte[] value, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Delete(attribute, [value]), dn);
        }

        /// <summary>Adds several values to an attribute. There must be at least one. The values are text (UTF-8).</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="values">The values, copied.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void AddSourceAttribute(string attribute, IEnumerable<string> values, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Add(attribute, Copy(values)), dn);
        }

        /// <summary>Adds several values to an attribute. There must be at least one. The values are binary.</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="values">The values, copied.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void AddSourceAttribute(string attribute, IEnumerable<byte[]> values, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Add(attribute, Copy(values)), dn);
        }

        /// <summary>Replaces all values of an attribute with these. No values removes the attribute. The values are text (UTF-8).</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="values">The values, copied.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void SetSourceAttribute(string attribute, IEnumerable<string> values, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Replace(attribute, Copy(values)), dn);
        }

        /// <summary>Replaces all values of an attribute with these. No values removes the attribute. The values are binary.</summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="values">The values, copied.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void SetSourceAttribute(string attribute, IEnumerable<byte[]> values, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Replace(attribute, Copy(values)), dn);
        }

        /// <summary>
        /// Removes an attribute with all its values. It is written as a replace without values, not as a delete, which the
        /// server would refuse for an attribute the entry does not have, together with the changes grouped with it.
        /// </summary>
        /// <param name="attribute">The attribute's name.</param>
        /// <param name="dn">The entry to change; without it, the event's entry. Name it in the call: <c>dn: "cn=staff,o=org"</c>.</param>
        protected void DeleteSourceAttribute(string attribute, string dn = EventEntry)
        {
            Changes().Modify(AttributeModification.Replace(attribute), dn);
        }

        /// <summary>
        /// Creates an entry. Attributes added straight after it with the functions above, for the same DN, become part of the
        /// new entry, so the attributes its class requires can be given here or there.
        /// </summary>
        /// <param name="dn">The new entry's DN.</param>
        /// <param name="objectClass">Its class. More classes go in with <see cref="AddSourceAttributeValue(string, string, string)"/>.</param>
        /// <param name="attributes">Its other attributes.</param>
        protected void AddSourceObject(string dn, string objectClass, params EntryAttribute[] attributes)
        {
            Changes().AddObject(dn, objectClass, attributes);
        }

        /// <summary>Deletes an entry. eDirectory refuses it when the entry has subordinates.</summary>
        /// <param name="dn">The entry to delete; without it, the event's entry.</param>
        protected void DeleteSourceObject(string dn = EventEntry)
        {
            Changes().DeleteObject(dn);
        }

        /// <summary>
        /// Renames an entry; the old name is removed from it. When it is the event's entry, later calls without a DN are
        /// for its new DN.
        /// </summary>
        /// <param name="newRdn">The new RDN, such as <c>cn=jane</c>, with a <c>,</c> in the value escaped (<c>cn=Doe\, Jane</c>).</param>
        /// <param name="dn">The entry to rename; without it, the event's entry.</param>
        protected void RenameSourceObject(string newRdn, string dn = EventEntry)
        {
            ArgumentNullException.ThrowIfNull(newRdn);
            Changes().Rename(newRdn, null, dn);
        }

        /// <summary>
        /// Moves an entry under another parent; it keeps its name. When it is the event's entry, later calls without a DN are
        /// for its new DN.
        /// </summary>
        /// <param name="newSuperior">The DN of the new parent.</param>
        /// <param name="dn">The entry to move; without it, the event's entry.</param>
        protected void MoveSourceObject(string newSuperior, string dn = EventEntry)
        {
            ArgumentNullException.ThrowIfNull(newSuperior);
            Changes().Rename(null, newSuperior, dn);
        }

        /// <summary>
        /// Writes back a record as it is, for what the other functions do not cover. It is never put together with the
        /// changes before or after it, so it can fail without them. A <see cref="RenameEntry"/> given here does not change
        /// which DN the calls without one are for.
        /// </summary>
        protected void WriteBackRecord(ChangeRecord record)
        {
            Changes().Add(record);
        }

        private static T[] Copy<T>(IEnumerable<T> values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return [.. values];
        }

        private SourceChanges Changes()
        {
            return this._changes.Value ?? throw new InvalidOperationException(
                "There is no event to write back for: call this within an event method (OnAdd, OnModify, ...) or a task it awaits.");
        }
    }
}