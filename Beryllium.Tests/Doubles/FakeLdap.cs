using Beryllium.Ldap;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Tests.Doubles
{
    /// <summary>
    /// A directory for the pool and write-back tests: entries by DN, a log of the operations every connection made, and
    /// a script that makes an operation fail before it is applied, or after (its answer lost with the connection).
    /// </summary>
    internal sealed class FakeLdap
    {
        // Operations of several connections run on pool threads at once; everything they change is changed under this.
        internal Lock Gate { get; } = new();

        public HashSet<string> Entries { get; } = new(StringComparer.Ordinal);

        /// <summary>Operations applied, e.g. "add cn=x,o=org objectClass[1]", "modify cn=x,o=org replace:title[1]" (with the number of values), "rename cn=x,o=org to cn=y,o=org".</summary>
        public List<string> Applied { get; } = [];

        public List<FakeLdapConnection> Opened { get; } = [];

        /// <summary>
        /// Attribute values of the entries given them with <see cref="SetValues"/> (by normalized DN, names ignoring case).
        /// A modify of such an entry is applied as eDirectory does, all or nothing: adding a value it has fails with
        /// "attribute or value exists", deleting one it lacks with "no such attribute". Other entries take any modify.
        /// </summary>
        public Dictionary<string, Dictionary<string, List<string>>> Values { get; } = new(StringComparer.Ordinal);

        public void SetValues(string dn, string attribute, params string[] values)
        {
            this.Add(dn);
            if (!this.Values.TryGetValue(DN.Normalize(dn), out Dictionary<string, List<string>>? attributes))
            {
                attributes = new(StringComparer.OrdinalIgnoreCase);
                this.Values[DN.Normalize(dn)] = attributes;
            }
            attributes[attribute] = [.. values];
        }

        public IReadOnlyList<string> ValuesOf(string dn, string attribute) =>
            this.Values.TryGetValue(DN.Normalize(dn), out Dictionary<string, List<string>>? attributes) && attributes.TryGetValue(attribute, out List<string>? values)
                ? values
                : [];

        /// <summary>Attributes that take one value: an add that would leave two fails with "constraint violation".</summary>
        public HashSet<string> SingleValued { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The server's option ldapPermissiveModify: adding a value that is there and deleting one that is not are taken
        /// for done, instead of refused.
        /// </summary>
        public bool PermissiveModify { get; set; }

        /// <summary>Attributes the account has no right to read: a read leaves them out, as eDirectory does.</summary>
        public HashSet<string> Unreadable { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Other names of attributes (an OID, an alias), by the schema name a read returns them under.</summary>
        public Dictionary<string, string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal string SchemaName(string attribute) => this.Aliases.GetValueOrDefault(attribute, attribute);

        /// <summary>For an operation about to run: an error to throw, and whether the operation is applied first.</summary>
        public Func<string, (Exception? Error, bool AfterApply)> Script { get; set; } = static _ => (null, false);

        /// <summary>
        /// Sets <see cref="Script"/> so that the first operation starting with <paramref name="prefix"/> fails with
        /// <paramref name="resultCode"/>: before it is applied, or with <paramref name="afterApply"/> once it is (its answer
        /// is lost). Every other operation works, the same one tried again included.
        /// </summary>
        public void FailOnce(string prefix, int resultCode, bool afterApply)
        {
            bool failed = false;
            this.Script = operation =>
            {
                if (failed || !operation.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return (null, false);
                }
                failed = true;
                return (Error(resultCode), afterApply);
            };
        }

        /// <summary>
        /// Operations that never get an answer (the task never completes, whatever the token), like a server that takes
        /// the request and goes quiet.
        /// </summary>
        public Func<string, bool> Hangs { get; set; } = static _ => false;

        /// <summary>Completes when an operation starts hanging.</summary>
        public TaskCompletionSource Hung { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Thrown by the next connects instead of connecting, while not null.</summary>
        public Exception? ConnectError { get; set; }

        private int _connects;

        public int Connects => Volatile.Read(ref this._connects);

        public Task<IPooledLdapConnection> ConnectAsync(Credentials credentials, CancellationToken ct)
        {
            FakeLdapConnection connection = new(this);
            lock (this.Gate)
            {
                Volatile.Write(ref this._connects, this._connects + 1);
                if (this.ConnectError is { } error)
                {
                    throw error;
                }
                this.Opened.Add(connection);
            }
            return Task.FromResult<IPooledLdapConnection>(connection);
        }

        public void Add(string dn) => this.Entries.Add(DN.Normalize(dn));

        public bool Has(string dn) => this.Entries.Contains(DN.Normalize(dn));

        public static LdapException Error(int resultCode) => new("fake", resultCode, "fake server message");

        /// <param name="record">Whether the operation goes in <see cref="Applied"/> (writes do, reads do not).</param>
        internal Task Run(string operation, Action apply, bool record = true)
        {
            if (this.Hangs(operation))
            {
                this.Hung.TrySetResult();
                return new TaskCompletionSource().Task;
            }
            lock (this.Gate)
            {
                (Exception? error, bool afterApply) = this.Script(operation);
                if (error is not null && !afterApply)
                {
                    throw error;
                }
                apply();
                if (record)
                {
                    this.Applied.Add(operation);
                }
                if (error is not null)
                {
                    throw error;
                }
            }
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeLdapConnection(FakeLdap directory) : IPooledLdapConnection
    {
        private volatile bool _connected = true;
        private volatile bool _disposed;

        public bool Connected { get => this._connected; set => this._connected = value; }

        public bool Disposed => this._disposed;

        /// <summary>Waits for the connection to be closed: the pool closes a failed one on the thread pool.</summary>
        public bool WaitClosed() => SpinWait.SpinUntil(() => this.Disposed, TimeSpan.FromSeconds(5));

        public int Pings { get; private set; }

        public Exception? PingError { get; set; }

        public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken)
        {
            string names = string.Join(",", entry.GetAttributeSet().Select(static a => $"{a.Value.Name}[{a.Value.Size()}]"));
            return directory.Run($"add {entry.Dn} {names}", () =>
            {
                if (!directory.Entries.Add(DN.Normalize(entry.Dn)))
                {
                    throw FakeLdap.Error(LdapException.EntryAlreadyExists);
                }
            });
        }

        public Task DeleteAsync(string dn, CancellationToken cancellationToken)
        {
            return directory.Run($"delete {dn}", () =>
            {
                if (!directory.Entries.Remove(DN.Normalize(dn)))
                {
                    throw FakeLdap.Error(LdapException.NoSuchObject);
                }
                directory.Values.Remove(DN.Normalize(dn));
            });
        }

        public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken)
        {
            string parts = string.Join(" ", modifications.Select(static m => $"{Kind(m.Op)}:{m.Attribute.Name}[{m.Attribute.Size()}]"));
            return directory.Run($"modify {dn} {parts}", () =>
            {
                if (!directory.Has(dn))
                {
                    throw FakeLdap.Error(LdapException.NoSuchObject);
                }
                if (directory.Values.TryGetValue(DN.Normalize(dn), out Dictionary<string, List<string>>? current))
                {
                    // On a copy, so a failing modification leaves the entry as it was.
                    Dictionary<string, List<string>> next = new(StringComparer.OrdinalIgnoreCase);
                    foreach ((string name, List<string> values) in current)
                    {
                        next[name] = [.. values];
                    }
                    foreach (LdapModification m in modifications)
                    {
                        string[] given = [.. m.Attribute.StringValueArray];
                        string attribute = directory.SchemaName(m.Attribute.Name);
                        List<string> values = next.TryGetValue(attribute, out List<string>? had) ? had : [];
                        switch (m.Op)
                        {
                            case LdapModification.Add:
                                if (directory.PermissiveModify)
                                {
                                    given = [.. given.Except(values)];
                                }
                                if (given.Any(values.Contains))
                                {
                                    throw FakeLdap.Error(LdapException.AttributeOrValueExists);
                                }
                                values.AddRange(given);
                                if (values.Count > 1 && directory.SingleValued.Contains(attribute))
                                {
                                    throw FakeLdap.Error(LdapException.ConstraintViolation);
                                }
                                break;
                            case LdapModification.Delete:
                                if (!directory.PermissiveModify && (values.Count == 0 || given.Any(v => !values.Contains(v))))
                                {
                                    throw FakeLdap.Error(LdapException.NoSuchAttribute);
                                }
                                values = given.Length == 0 ? [] : [.. values.Except(given)];
                                break;
                            default:
                                values = [.. given];
                                break;
                        }
                        if (values.Count == 0)
                        {
                            next.Remove(attribute); // an attribute without values is not there
                        }
                        else
                        {
                            next[attribute] = values;
                        }
                    }
                    directory.Values[DN.Normalize(dn)] = next;
                }
            });
        }

        public Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken)
        {
            lock (directory.Gate)
            {
                return Task.FromResult(directory.ValuesOf(dn, directory.SchemaName(attribute)).Contains(System.Text.Encoding.UTF8.GetString(value)));
            }
        }

        public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken)
        {
            string newDn = (newParent ?? DN.Parent(dn)) is { Length: > 0 } parent ? $"{newRdn},{parent}" : newRdn;
            return directory.Run($"rename {dn} to {newDn}", () =>
            {
                if (!directory.Has(dn))
                {
                    throw FakeLdap.Error(LdapException.NoSuchObject);
                }
                if (directory.Has(newDn))
                {
                    throw FakeLdap.Error(LdapException.EntryAlreadyExists);
                }
                directory.Entries.Remove(DN.Normalize(dn));
                directory.Add(newDn);
                if (directory.Values.Remove(DN.Normalize(dn), out Dictionary<string, List<string>>? values))
                {
                    directory.Values[DN.Normalize(newDn)] = values;
                }
            });
        }

        /// <summary>
        /// The entry's values as <see cref="FakeLdap.SetValues"/> gave them, of the attributes named (all for "*", none
        /// for "1.1"); null for no such entry. Scripted as "read DN", so a test can make it fail; not listed in Applied.
        /// </summary>
        public async Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken)
        {
            LdapEntry? entry = null;
            await directory.Run($"read {dn}", record: false, apply: () =>
            {
                if (!directory.Has(dn))
                {
                    return;
                }
                LdapAttributeSet set = [];
                if (directory.Values.TryGetValue(DN.Normalize(dn), out Dictionary<string, List<string>>? values))
                {
                    foreach ((string name, List<string> given) in values)
                    {
                        if (!directory.Unreadable.Contains(name)
                            && (attributes.Contains("*") || attributes.Select(directory.SchemaName).Contains(name, StringComparer.OrdinalIgnoreCase)))
                        {
                            set.Add(new LdapAttribute(name, [.. given]));
                        }
                    }
                }
                entry = new LdapEntry(dn, set);
            });
            return entry;
        }

        public Task PingAsync(CancellationToken cancellationToken)
        {
            this.Pings++;
            return this.PingError is { } error ? Task.FromException(error) : Task.CompletedTask;
        }

        public void Dispose()
        {
            this._disposed = true;
            this._connected = false;
        }

        private static string Kind(int op) => op switch
        {
            LdapModification.Add => "add",
            LdapModification.Delete => "delete",
            _ => "replace",
        };
    }
}