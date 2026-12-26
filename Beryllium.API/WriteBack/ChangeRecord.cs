namespace Beryllium.API
{
    /// <summary>
    /// One change to write back. Record equality compares the lists by reference, not their contents.
    /// The DN is not parsed here: eDirectory decides whether it is valid, and refuses the record if not.
    /// </summary>
    public abstract record ChangeRecord
    {
        /// <summary>
        /// Only this assembly derives from it, so the service knows every kind of record it has to apply:
        /// <see cref="AddEntry"/>, <see cref="DeleteEntry"/>, <see cref="ModifyEntry"/> and <see cref="RenameEntry"/>.
        /// </summary>
        private protected ChangeRecord(string dn)
        {
            this.Dn = Require.NotBlank(dn, nameof(dn));
        }

        /// <summary>The entry the record changes. It must not be blank.</summary>
        public string Dn { get; }

        /// <summary>The kind of change: <c>add</c>, <c>delete</c>, <c>modify</c> or <c>modrdn</c>.</summary>
        public abstract string ChangeType { get; }
    }
}