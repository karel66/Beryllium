namespace Beryllium.API
{
    /// <summary>Creates an entry.</summary>
    public sealed record AddEntry(string Dn, IReadOnlyList<EntryAttribute> Attributes) : ChangeRecord(Dn)
    {
        /// <summary>
        /// The attributes of the new entry. There must be at least one, usually <c>objectClass</c>. An attribute named twice
        /// (names ignore case) gets the values of both.
        /// </summary>
        public IReadOnlyList<EntryAttribute> Attributes { get; } = Require.NotEmpty(Attributes, nameof(Attributes));

        /// <inheritdoc/>
        public override string ChangeType => "add";
    }
}