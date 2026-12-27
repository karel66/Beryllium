using Beryllium.API;
using Beryllium.Ldap;

using Novell.Directory.Ldap;

namespace Beryllium.Handlers
{
    /// <summary>
    /// Applies one record of a write-back on a connection, and finds out whether one that is refused had been applied before.
    /// <see cref="WriteBack"/> decides which record is next and what is tried again.
    /// </summary>
    internal static class RecordWriter
    {
        /// <summary>A read of no attributes: only whether the entry exists.</summary>
        private static readonly string[] NoAttributes = ["1.1"];

        /// <summary>Applies one record; <paramref name="mayAlreadyBeApplied"/> accepts the results that show it was applied before.</summary>
        public static async Task ApplyAsync(IPooledLdapConnection connection, ChangeRecord record, bool mayAlreadyBeApplied, CancellationToken ct)
        {
            try
            {
                switch (record)
                {
                    case AddEntry add:
                        LdapAttributeSet attributes = [];
                        foreach (EntryAttribute attribute in add.Attributes)
                        {
                            // An add carries each attribute once, and LdapAttributeSet.Add ignores a name it already has,
                            // so a name given twice (in any case) adds its values to the first.
                            if (attributes.TryGetValue(attribute.Name, out LdapAttribute? first))
                            {
                                foreach (byte[] value in attribute.Values)
                                {
                                    first.AddValue(value);
                                }
                            }
                            else
                            {
                                _ = attributes.Add(ToLdap(attribute.Name, attribute.Values));
                            }
                        }
                        await connection.AddAsync(new LdapEntry(add.Dn, attributes), ct);
                        break;
                    case DeleteEntry delete:
                        await connection.DeleteAsync(delete.Dn, ct);
                        break;
                    case ModifyEntry modify:
                        LdapModification[] modifications = [.. modify.Modifications.Select(static m => new LdapModification(m.Kind switch
                        {
                            ModificationKind.Add => LdapModification.Add,
                            ModificationKind.Delete => LdapModification.Delete,
                            _ => LdapModification.Replace,
                        }, ToLdap(m.Attribute, m.Values)))];
                        await connection.ModifyAsync(modify.Dn, modifications, ct);
                        break;
                    case RenameEntry rename:
                        await connection.RenameAsync(rename.Dn, rename.NewRdn, rename.NewSuperior, rename.DeleteOldRdn, ct);
                        break;
                    default:
                        // ChangeRecord can only be derived in Beryllium.API, so this is a bug, not a handler's mistake.
                        throw new InvalidOperationException($"Unknown change record type {record.GetType().Name}.");
                }
            }
            catch (LdapException ex) when (mayAlreadyBeApplied && !LdapErrors.IsTransient(ex))
            {
                if (!await AlreadyAppliedAsync(connection, record, ex, ct))
                {
                    throw;
                }
            }
        }

        private static async Task<bool> AlreadyAppliedAsync(IPooledLdapConnection connection, ChangeRecord record, LdapException ex, CancellationToken ct)
        {
            try
            {
                return (record, ex.ResultCode) switch
                {
                    (AddEntry, LdapException.EntryAlreadyExists) => true,
                    (DeleteEntry, LdapException.NoSuchObject) => true,
                    (ModifyEntry modify, LdapException.AttributeOrValueExists or LdapException.NoSuchAttribute) => await HoldsAsync(connection, modify, ct),
                    (RenameEntry rename, LdapException.NoSuchObject or LdapException.EntryAlreadyExists) =>
                        await connection.ReadAsync(rename.Dn, NoAttributes, ct) is null
                        && await connection.ReadAsync(NewDn(rename), NoAttributes, ct) is not null,
                    _ => false,
                };
            }
            catch (LdapException check) when (!LdapErrors.IsTransient(check))
            {
                // The entry cannot be read as needed: the record's own error stands. A busy server (as after a move) has
                // not answered the check, so that error goes on to the caller, which waits and tries the record again.
                return false;
            }
        }

        /// <summary>
        /// Whether the entry is now as <paramref name="modify"/> leaves it. A modify is all or nothing, so one conflicting
        /// modification ("value exists", "no such attribute") does not show that the first try was applied: it may never
        /// have arrived, and then none of it was. An attribute's modifications are followed in order, as the server
        /// applies them, because later ones build on earlier ones (a replace, then an add): after a replace or a whole
        /// delete, the attribute must have exactly the values that leaves; before one, the values last added must be there
        /// and the values last deleted must not. Values are compared by the server (LDAP compare), with the attribute's
        /// matching rule; following the modifications compares them byte for byte.
        /// </summary>
        private static async Task<bool> HoldsAsync(IPooledLdapConnection connection, ModifyEntry modify, CancellationToken ct)
        {
            foreach (IGrouping<string, AttributeModification> modificationsByAttribute in modify.Modifications.GroupBy(static m => m.Attribute, StringComparer.OrdinalIgnoreCase))
            {
                List<byte[]>? exact = null; // every value, once a replace or a whole delete says what they are
                List<byte[]> present = [], absent = [];
                foreach (AttributeModification modification in modificationsByAttribute)
                {
                    switch (modification.Kind)
                    {
                        case ModificationKind.Replace:
                            exact = [.. modification.Values];
                            break;
                        case ModificationKind.Delete when modification.Values.Count == 0:
                            exact = [];
                            break;
                        case ModificationKind.Add when exact is not null:
                            exact.AddRange(modification.Values.Where(v => !Contains(exact, v)));
                            break;
                        case ModificationKind.Delete when exact is not null:
                            _ = exact.RemoveAll(v => Contains(modification.Values, v));
                            break;
                        case ModificationKind.Add:
                            present.AddRange(modification.Values);
                            _ = absent.RemoveAll(v => Contains(modification.Values, v));
                            break;
                        default:
                            absent.AddRange(modification.Values);
                            _ = present.RemoveAll(v => Contains(modification.Values, v));
                            break;
                    }
                }
                bool holds = exact is not null
                    ? await CountValuesAsync(connection, modify.Dn, modificationsByAttribute.Key, ct) == exact.Count
                        && await HasAllAsync(connection, modify.Dn, modificationsByAttribute.Key, exact, ct)
                    : await HasAllAsync(connection, modify.Dn, modificationsByAttribute.Key, present, ct)
                        && !await HasAnyAsync(connection, modify.Dn, modificationsByAttribute.Key, absent, ct);
                if (!holds)
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>How many values the entry's attribute has (0 when it has none); null when the entry is gone, which no count matches.</summary>
        private static async Task<int?> CountValuesAsync(IPooledLdapConnection connection, string dn, string attribute, CancellationToken ct)
        {
            LdapEntry? entry = await connection.ReadAsync(dn, [attribute], ct);
            if (entry is null)
            {
                return null;
            }
            LdapAttributeSet attributes = entry.GetAttributeSet();
            if (attributes.TryGetValue(attribute, out LdapAttribute? values))
            {
                return values.Size();
            }
            // Asked for by OID or another of its names, the attribute comes back under its schema name. Only one was asked for.
            return attributes.Count == 1 ? attributes.Single().Value.Size() : 0;
        }

        private static bool Contains(IEnumerable<byte[]> values, byte[] value) => values.Any(v => v.AsSpan().SequenceEqual(value));

        private static async Task<bool> HasAllAsync(IPooledLdapConnection connection, string dn, string attribute, IEnumerable<byte[]> values, CancellationToken ct)
        {
            foreach (byte[] value in values)
            {
                if (!await connection.HasValueAsync(dn, attribute, value, ct))
                {
                    return false;
                }
            }
            return true;
        }

        private static async Task<bool> HasAnyAsync(IPooledLdapConnection connection, string dn, string attribute, IEnumerable<byte[]> values, CancellationToken ct)
        {
            foreach (byte[] value in values)
            {
                if (await connection.HasValueAsync(dn, attribute, value, ct))
                {
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// The DN of the entry after the rename: the new RDN under the new superior, or under the old parent. An entry
        /// without a parent gets the RDN alone.
        /// </summary>
        public static string NewDn(RenameEntry rename) =>
            (rename.NewSuperior ?? DN.Parent(rename.Dn)) is { Length: > 0 } parent ? $"{rename.NewRdn},{parent}" : rename.NewRdn;

        private static LdapAttribute ToLdap(string name, IReadOnlyList<byte[]> values)
        {
            LdapAttribute attribute = new(name);
            foreach (byte[] value in values)
            {
                attribute.AddValue(value);
            }
            return attribute;
        }
    }
}