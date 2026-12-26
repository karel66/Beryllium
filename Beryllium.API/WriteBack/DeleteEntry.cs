namespace Beryllium.API
{
    /// <summary>Deletes an entry. eDirectory refuses it when the entry has subordinates.</summary>
    public sealed record DeleteEntry(string Dn) : ChangeRecord(Dn)
    {
        /// <inheritdoc/>
        public override string ChangeType => "delete";
    }
}