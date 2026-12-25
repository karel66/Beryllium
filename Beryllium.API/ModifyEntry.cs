namespace Beryllium.API
{
    /// <summary>Changes the attributes of an entry, in order, all or none.</summary>
    public sealed record ModifyEntry(string Dn, IReadOnlyList<AttributeModification> Modifications) : ChangeRecord(Dn)
    {
        /// <summary>The changes to make. There must be at least one.</summary>
        public IReadOnlyList<AttributeModification> Modifications { get; } = Require.NotEmpty(Modifications, nameof(Modifications));

        /// <inheritdoc/>
        public override string ChangeType => "modify";
    }
}