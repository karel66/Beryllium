using System.Text;

namespace Beryllium.API
{
    /// <summary>Changes the attributes of an entry, in order, all or none.</summary>
    public sealed record ModifyEntry(string Dn, IReadOnlyList<AttributeModification> Modifications) : ChangeRecord(Dn)
    {
        /// <summary>The changes to make. There must be at least one.</summary>
        public IReadOnlyList<AttributeModification> Modifications { get; } = Require.NotEmpty(Modifications, nameof(Modifications));

        /// <inheritdoc/>
        public override string ChangeType => "modify";

        /// <inheritdoc/>
        private protected override void WriteBody(StringBuilder text)
        {
            foreach (AttributeModification modification in this.Modifications)
            {
                text.Append(modification.Kind.ToString().ToLowerInvariant()).Append(": ").Append(modification.Attribute).Append('\n');
                WriteValues(text, modification.Attribute, modification.Values);
                text.Append("-\n");
            }
        }
    }
}