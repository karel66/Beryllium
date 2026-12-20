namespace Beryllium.API
{
    /// <summary>
    /// One change to one attribute of an entry. Values are bytes so that binary attributes work; the static methods
    /// taking strings write UTF-8.
    /// </summary>
    public sealed record AttributeModification(ModificationKind Kind, string Attribute, IReadOnlyList<byte[]> Values)
    {
        /// <summary>The kind of change.</summary>
        public ModificationKind Kind { get; } = Enum.IsDefined(Kind) ? Kind : throw new ArgumentException("Unknown modification kind.", nameof(Kind));

        /// <summary>The attribute name, or OID. It must start with a letter or digit (a line starting with <c>-</c> or <c>#</c> means something else in LDIF), and not contain CR, LF, NUL or <c>:</c> or end with whitespace, which would make <see cref="ChangeRecord.ToString"/> invalid LDIF. Inner spaces are allowed.</summary>
        public string Attribute { get; } = Require.AttributeName(Attribute, nameof(Attribute));

        /// <summary>The values, copied. <see cref="ModificationKind.Add"/> needs at least one.</summary>
        public IReadOnlyList<byte[]> Values { get; } = Require.Values(Values, nameof(Values), Kind != ModificationKind.Add);

        /// <summary>Adds text values to an attribute.</summary>
        public static AttributeModification Add(string attribute, params string[] values) => new(ModificationKind.Add, attribute, Require.Utf8(values));

        /// <summary>Adds binary values to an attribute. The values are a list, not <c>params</c>, so that a call without values is not ambiguous with the text overload.</summary>
        public static AttributeModification Add(string attribute, IReadOnlyList<byte[]> values) => new(ModificationKind.Add, attribute, values);

        /// <summary>Removes text values from an attribute, or the whole attribute when there are none.</summary>
        public static AttributeModification Delete(string attribute, params string[] values) => new(ModificationKind.Delete, attribute, Require.Utf8(values));

        /// <summary>Removes binary values from an attribute, or the whole attribute when there are none.</summary>
        public static AttributeModification Delete(string attribute, IReadOnlyList<byte[]> values) => new(ModificationKind.Delete, attribute, values);

        /// <summary>Replaces the values of an attribute with text values. With no values it removes the attribute.</summary>
        public static AttributeModification Replace(string attribute, params string[] values) => new(ModificationKind.Replace, attribute, Require.Utf8(values));

        /// <summary>Replaces the values of an attribute with binary values. With no values it removes the attribute.</summary>
        public static AttributeModification Replace(string attribute, IReadOnlyList<byte[]> values) => new(ModificationKind.Replace, attribute, values);
    }
}