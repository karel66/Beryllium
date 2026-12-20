using System.Text;

namespace Beryllium.API
{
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
}