using System.Text;

namespace Beryllium.API
{
    /// <summary>Renames an entry, and moves it when <see cref="NewSuperior"/> is set.</summary>
    public sealed record RenameEntry(string Dn, string NewRdn, bool DeleteOldRdn = true, string? NewSuperior = null) : ChangeRecord(Dn)
    {
        /// <summary>
        /// The new RDN, for example <c>cn=jane</c>: one RDN, not a DN (a <c>,</c> in the value is escaped, <c>cn=Doe\, Jane</c>).
        /// To move the entry, set <see cref="NewSuperior"/>.
        /// </summary>
        public string NewRdn { get; } = Require.Rdn(NewRdn, nameof(NewRdn));

        /// <summary>Whether the old RDN value is removed from the entry (the default) or kept as an extra value.</summary>
        public bool DeleteOldRdn { get; } = DeleteOldRdn;

        /// <summary>The DN of the new parent, or null to keep the parent. It must not be blank when set.</summary>
        public string? NewSuperior { get; } = NewSuperior is null ? null : Require.NotBlank(NewSuperior, nameof(NewSuperior));

        /// <inheritdoc/>
        public override string ChangeType => "modrdn";

        /// <inheritdoc/>
        private protected override void WriteBody(StringBuilder text)
        {
            Ldif.Line(text, "newrdn", Encoding.UTF8.GetBytes(this.NewRdn));
            text.Append("deleteoldrdn: ").Append(this.DeleteOldRdn ? '1' : '0').Append('\n');
            if (this.NewSuperior is not null)
            {
                Ldif.Line(text, "newsuperior", Encoding.UTF8.GetBytes(this.NewSuperior));
            }
        }
    }
}