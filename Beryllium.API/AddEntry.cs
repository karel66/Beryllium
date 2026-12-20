using System.Text;

namespace Beryllium.API
{
    /// <summary>Creates an entry.</summary>
    public sealed record AddEntry(string Dn, IReadOnlyList<EntryAttribute> Attributes) : ChangeRecord(Dn)
    {
        /// <summary>
        /// The attributes of the new entry. There must be at least one, usually <c>objectClass</c>. An attribute named twice
        /// (names ignore case) gets the values of both, as repeated lines do in LDIF.
        /// </summary>
        public IReadOnlyList<EntryAttribute> Attributes { get; } = Require.NotEmpty(Attributes, nameof(Attributes));

        /// <inheritdoc/>
        public override string ChangeType => "add";

        /// <inheritdoc/>
        private protected override void WriteBody(StringBuilder text)
        {
            foreach (EntryAttribute attribute in this.Attributes)
            {
                WriteValues(text, attribute.Name, attribute.Values);
            }
        }
    }
}