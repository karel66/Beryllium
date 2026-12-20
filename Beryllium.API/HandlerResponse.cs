using System.Text;

namespace Beryllium.API
{
    /// <summary>
    /// What a handler asks Beryllium to write back to eDirectory after a change: a list of change records, applied in
    /// order. The records are checked when they are built, in the handler, so a mistake fails the handler's own call and
    /// nothing is half-applied. The response copies the list, so changing the handler's list afterwards changes nothing.
    /// </summary>
    public sealed class HandlerResponse
    {
        /// <summary>A response that writes nothing.</summary>
        public static HandlerResponse None { get; } = new();

        /// <summary>Creates a response of the given records.</summary>
        /// <exception cref="ArgumentException">A record is null.</exception>
        public HandlerResponse(params ChangeRecord[] records)
            : this((IEnumerable<ChangeRecord>)records)
        {
        }

        /// <summary>Creates a response of the given records.</summary>
        /// <exception cref="ArgumentException">A record is null.</exception>
        public HandlerResponse(IEnumerable<ChangeRecord> records)
        {
            ArgumentNullException.ThrowIfNull(records);
            ChangeRecord[] copy = [.. records];
            foreach (ChangeRecord record in copy)
            {
                if (record is null)
                {
                    throw new ArgumentException("A change record is null.", nameof(records));
                }
            }

            this.Records = copy;
        }

        /// <summary>The records to apply, in order.</summary>
        public IReadOnlyList<ChangeRecord> Records { get; }
    }

    /// <summary>
    /// One change to write back. Record equality compares the lists by reference, not their contents.
    /// <see cref="object.ToString"/> returns the record as LDIF (RFC 2849), values included,
    /// so do not log a record; log its <see cref="Dn"/> and <see cref="ChangeType"/>. The DN is not parsed here:
    /// eDirectory decides whether it is valid, and refuses the record if not.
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

        /// <summary>The LDIF change type: <c>add</c>, <c>delete</c>, <c>modify</c> or <c>modrdn</c>.</summary>
        public abstract string ChangeType { get; }

        /// <summary>Writes the lines after <c>changetype:</c>, each ending in a line feed.</summary>
        private protected abstract void WriteBody(StringBuilder text);

        /// <summary>The record as LDIF, without a trailing blank line. Values that are not safe as text are base64.</summary>
        public sealed override string ToString()
        {
            StringBuilder text = new();
            Ldif.Line(text, "dn", Encoding.UTF8.GetBytes(this.Dn));
            text.Append("changetype: ").Append(this.ChangeType).Append('\n');
            this.WriteBody(text);
            return text.ToString().TrimEnd('\n');
        }

        /// <summary>Writes <c>name: value</c> for each value.</summary>
        private protected static void WriteValues(StringBuilder text, string name, IReadOnlyList<byte[]> values)
        {
            foreach (byte[] value in values)
            {
                Ldif.Line(text, name, value);
            }
        }
    }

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

    /// <summary>Deletes an entry. eDirectory refuses it when the entry has subordinates.</summary>
    public sealed record DeleteEntry(string Dn) : ChangeRecord(Dn)
    {
        /// <inheritdoc/>
        public override string ChangeType => "delete";

        /// <inheritdoc/>
        private protected override void WriteBody(StringBuilder text)
        {
        }
    }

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

    /// <summary>What a modification does to an attribute.</summary>
    public enum ModificationKind
    {
        /// <summary>Adds the values to the attribute.</summary>
        Add,

        /// <summary>Removes the values, or the whole attribute when there are none.</summary>
        Delete,

        /// <summary>Replaces all values with the given ones. With no values it removes the attribute.</summary>
        Replace,
    }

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

    /// <summary>Argument checks that copy what they check, so a handler cannot change a record afterwards.</summary>
    internal static class Require
    {
        public static string NotBlank(string? value, string name) => string.IsNullOrWhiteSpace(value) ? throw new ArgumentException("Must not be blank.", name) : value;

        public static string AttributeName(string? value, string name)
        {
            string text = NotBlank(value, name);
            // An LDIF line that starts with '-' ends a modification and one that starts with '#' is a comment, so a name
            // must start with a letter or digit (a name or an OID). Inner spaces stay: eDirectory has names like "Login Disabled".
            if (text.AsSpan().IndexOfAny("\r\n\0:") >= 0 || !char.IsAsciiLetterOrDigit(text[0]) || char.IsWhiteSpace(text[^1]))
            {
                throw new ArgumentException("Must start with a letter or digit, not end with whitespace, and not contain CR, LF, NUL or ':'.", name);
            }

            return text;
        }

        /// <summary>
        /// One RDN, such as <c>cn=jane</c>, <c>cn=Doe\, Jane</c> or <c>cn=jane+uid=7</c>: each part an attribute type (a
        /// name or OID: letters, digits, '-' and '.'), '=' and a value that is not empty, with no unescaped ',' or ';',
        /// which would make it a DN (the new DN would then be that DN under the old parent, and the rename would go
        /// elsewhere), and no '\' at the end, which would escape the ',' the new DN is joined with. A value of only spaces
        /// is empty (unescaped spaces at the ends of a value are not part of it; write <c>cn=\ </c> for a space), and CR,
        /// LF and NUL are refused as in attribute names: they would break the LDIF a record is written as.
        /// </summary>
        public static string Rdn(string? value, string name)
        {
            const string Expected = "Must be an RDN like cn=jane: an attribute, '=' and a value, or several joined by '+'.";
            string text = NotBlank(value, name);
            if (text.AsSpan().IndexOfAny("\r\n\0") >= 0)
            {
                throw new ArgumentException("Must not contain CR, LF or NUL.", name);
            }

            int start = 0; // of the current part
            int equals = -1; // its first unescaped '=', or -1
            for (int i = 0; i <= text.Length; i++)
            {
                char c = i < text.Length ? text[i] : '+'; // the end closes the last part
                switch (c)
                {
                    case '\\':
                        if (i + 1 >= text.Length)
                        {
                            throw new ArgumentException("Must not end with an unescaped '\\'; write a '\\' in the value as \\\\.", name);
                        }

                        i++; // the escaped character (or the first of two hex digits) is part of the value
                        break;
                    case '=' when equals < 0:
                        equals = i;
                        break;
                    case ',' or ';':
                        throw new ArgumentException("Must be one RDN (like cn=jane), not a DN; escape a ',' in the value as \\,.", name);
                    case '+':
                        if (equals < 0 || !IsAttributeType(text.AsSpan(start, equals - start)) || text.AsSpan(equals + 1, i - equals - 1).IsWhiteSpace())
                        {
                            throw new ArgumentException(Expected, name);
                        }

                        start = i + 1;
                        equals = -1;
                        break;
                }
            }
            return text;
        }

        private static bool IsAttributeType(ReadOnlySpan<char> type)
        {
            if (type.IsEmpty || !char.IsAsciiLetterOrDigit(type[0]))
            {
                return false;
            }

            foreach (char c in type)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.'))
                {
                    return false;
                }
            }
            return true;
        }

        public static IReadOnlyList<T> NotEmpty<T>(IReadOnlyList<T>? items, string name)
            where T : class
        {
            ArgumentNullException.ThrowIfNull(items, name);
            T[] copy = [.. items];
            if (copy.Length == 0)
            {
                throw new ArgumentException("Needs at least one item.", name);
            }

            if (Array.IndexOf(copy, null) >= 0)
            {
                throw new ArgumentException("Must not contain null.", name);
            }

            return copy;
        }

        public static IReadOnlyList<byte[]> Values(IReadOnlyList<byte[]>? values, string name, bool mayBeEmpty)
        {
            ArgumentNullException.ThrowIfNull(values, name);
            byte[][] copy = new byte[values.Count][];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = values[i]?.ToArray() ?? throw new ArgumentException("A value is null.", name);
            }

            if (copy.Length == 0 && !mayBeEmpty)
            {
                throw new ArgumentException("Needs at least one value.", name);
            }

            return copy;
        }

        public static IReadOnlyList<byte[]> Utf8(string[]? values)
        {
            ArgumentNullException.ThrowIfNull(values);
            return [.. values.Select(static v => Encoding.UTF8.GetBytes(v ?? throw new ArgumentException("A value is null.", nameof(values))))];
        }
    }

    /// <summary>Writes LDIF lines.</summary>
    internal static class Ldif
    {
        /// <summary>Writes <c>name: value</c>, or <c>name:: base64</c> when the value is not an RFC 2849 SAFE-STRING.</summary>
        public static void Line(StringBuilder text, string name, byte[] value)
        {
            if (IsSafe(value))
            {
                text.Append(name).Append(": ").Append(Encoding.ASCII.GetString(value)).Append('\n');
            }
            else
            {
                text.Append(name).Append(":: ").Append(Convert.ToBase64String(value)).Append('\n');
            }
        }

        private static bool IsSafe(byte[] value)
        {
            if (value.Length == 0)
            {
                return true;
            }

            if (value[0] is (byte)' ' or (byte)':' or (byte)'<' || value[^1] == (byte)' ')
            {
                return false;
            }

            foreach (byte b in value)
            {
                if (b is 0 or 10 or 13 or > 0x7F)
                {
                    return false;
                }
            }

            return true;
        }
    }
}