using System.Text;

namespace Beryllium.API
{
    /// <summary>
    /// An entry as <see cref="IDirectoryReader.ReadEntryAsync"/> read it: its DN and the values of the attributes read,
    /// as the server sent them (bytes). Attribute names ignore case, as in LDAP. An attribute the entry has no value
    /// of is not there.
    /// </summary>
    public sealed class DirectoryEntry
    {
        private readonly Dictionary<string, IReadOnlyList<byte[]>> _attributes;

        /// <param name="dn">The entry's DN.</param>
        /// <param name="attributes">
        /// The attributes read. One without values is left out; the values of one given more than once are put together.
        /// </param>
        public DirectoryEntry(string dn, IEnumerable<KeyValuePair<string, IReadOnlyList<byte[]>>> attributes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(dn);
            ArgumentNullException.ThrowIfNull(attributes);
            this.Dn = dn;
            this._attributes = new(StringComparer.OrdinalIgnoreCase);
            foreach ((string name, IReadOnlyList<byte[]> values) in attributes)
            {
                string attribute = Require.NotBlank(name, nameof(attributes));
                IReadOnlyList<byte[]> given = Require.Values(values, nameof(attributes), mayBeEmpty: true);
                if (given.Count > 0)
                {
                    this._attributes[attribute] = this._attributes.TryGetValue(attribute, out IReadOnlyList<byte[]>? had) ? [.. had, .. given] : given;
                }
            }
        }

        /// <summary>The entry's DN as the server gave it.</summary>
        public string Dn { get; }

        /// <summary>The attributes read, by name (ignoring case), each with its values as bytes.</summary>
        public IReadOnlyDictionary<string, IReadOnlyList<byte[]>> Attributes => this._attributes;

        /// <summary>Whether the entry has a value of <paramref name="attribute"/>.</summary>
        public bool Has(string attribute) => this._attributes.ContainsKey(attribute);

        /// <summary>The values of <paramref name="attribute"/> as bytes (binary attributes such as GUID); empty when it has none.</summary>
        public IReadOnlyList<byte[]> GetBytes(string attribute) =>
            this._attributes.TryGetValue(attribute, out IReadOnlyList<byte[]>? values) ? values : [];

        /// <summary>The values of <paramref name="attribute"/> as text (UTF-8, as LDAP sends strings); empty when it has none.</summary>
        public IReadOnlyList<string> GetStrings(string attribute) => [.. GetBytes(attribute).Select(static v => Encoding.UTF8.GetString(v))];

        /// <summary>The first value of <paramref name="attribute"/> as text, or null when it has none.</summary>
        public string? GetString(string attribute) => GetBytes(attribute) is [byte[] first, ..] ? Encoding.UTF8.GetString(first) : null;
    }
}