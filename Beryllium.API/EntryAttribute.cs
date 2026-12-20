namespace Beryllium.API
{
    /// <summary>
    /// An attribute of a new entry. Values are bytes so that binary attributes work; use the string constructor for
    /// text, which is UTF-8.
    /// </summary>
    public sealed record EntryAttribute(string Name, IReadOnlyList<byte[]> Values)
    {
        /// <summary>Creates an attribute of text values.</summary>
        public EntryAttribute(string name, params string[] values)
            : this(name, Require.Utf8(values))
        {
        }

        /// <summary>The attribute name, or OID. It must start with a letter or digit (a line starting with <c>-</c> or <c>#</c> means something else in LDIF), and not contain CR, LF, NUL or <c>:</c> or end with whitespace, which would make <see cref="ChangeRecord.ToString"/> invalid LDIF. Inner spaces are allowed.</summary>
        public string Name { get; } = Require.AttributeName(Name, nameof(Name));

        /// <summary>The values, copied. There must be at least one.</summary>
        public IReadOnlyList<byte[]> Values { get; } = Require.Values(Values, nameof(Values), false);
    }
}