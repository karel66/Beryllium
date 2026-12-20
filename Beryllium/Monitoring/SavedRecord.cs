using Beryllium.API;

namespace Beryllium.Monitoring
{
    /// <summary>
    /// A change record a handler returned, as it is kept in pending.db until it is written back (see
    /// <see cref="PendingEvent.Records"/>). The API's record types check their values when built, so reading one back
    /// builds the record again through them.
    /// </summary>
    internal sealed record SavedRecord
    {
        public required string Type { get; init; }

        public required string Dn { get; init; }

        /// <summary>An add's attributes, or a modify's modifications.</summary>
        public List<SavedAttribute>? Attributes { get; init; }

        public string? NewRdn { get; init; }

        public bool DeleteOldRdn { get; init; }

        public string? NewSuperior { get; init; }

        public static SavedRecord From(ChangeRecord record) => record switch
        {
            AddEntry add => new SavedRecord
            {
                Type = add.ChangeType,
                Dn = add.Dn,
                Attributes = [.. add.Attributes.Select(static a => new SavedAttribute(a.Name, [.. a.Values]))],
            },
            DeleteEntry delete => new SavedRecord { Type = delete.ChangeType, Dn = delete.Dn },
            ModifyEntry modify => new SavedRecord
            {
                Type = modify.ChangeType,
                Dn = modify.Dn,
                Attributes = [.. modify.Modifications.Select(static m => new SavedAttribute(m.Attribute, [.. m.Values], m.Kind))],
            },
            RenameEntry rename => new SavedRecord
            {
                Type = rename.ChangeType,
                Dn = rename.Dn,
                NewRdn = rename.NewRdn,
                DeleteOldRdn = rename.DeleteOldRdn,
                NewSuperior = rename.NewSuperior,
            },
            _ => throw new NotSupportedException($"Unknown change record {record.GetType().Name}."),
        };

        /// <summary>The record again. Throws <see cref="ArgumentException"/> or <see cref="NotSupportedException"/> for one that is not valid.</summary>
        public ChangeRecord ToRecord() => this.Type switch
        {
            "add" => new AddEntry(this.Dn, [.. Required(this.Attributes).Select(static a => new EntryAttribute(a.Name, a.Values))]),
            "delete" => new DeleteEntry(this.Dn),
            "modify" => new ModifyEntry(this.Dn, [.. Required(this.Attributes).Select(static a =>
                new AttributeModification(a.Kind ?? throw new NotSupportedException("A saved modification has no kind."), a.Name, a.Values))]),
            "modrdn" => new RenameEntry(this.Dn, this.NewRdn ?? throw new NotSupportedException("A saved rename has no new RDN."),
                this.DeleteOldRdn, this.NewSuperior),
            _ => throw new NotSupportedException($"Unknown saved record type '{this.Type}'."),
        };

        private static List<SavedAttribute> Required(List<SavedAttribute>? attributes) =>
            attributes ?? throw new NotSupportedException("A saved record has no attributes.");
    }

    /// <summary>An attribute of a saved add, or (with <see cref="Kind"/>) a modification of a saved modify.</summary>
    internal sealed record SavedAttribute(string Name, List<byte[]> Values, ModificationKind? Kind = null);
}