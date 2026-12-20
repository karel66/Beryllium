using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>
    /// A directory for the pool and write-back tests: entries by DN, a log of the operations every connection made, and
    /// a script that makes an operation fail before it is applied, or after (its answer lost with the connection).
    /// </summary>
    internal sealed class FakeLdap
    {
        public HashSet<string> Entries { get; } = new(StringComparer.Ordinal);

        /// <summary>Operations applied, e.g. "add cn=x,o=org", "modify cn=x,o=org replace:title", "rename cn=x,o=org to cn=y,o=org".</summary>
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

        /// <summary>For an operation about to run: an error to throw, and whether the operation is applied first.</summary>
        public Func<string, (Exception? Error, bool AfterApply)> Script { get; set; } = static _ => (null, false);

        /// <summary>
        /// Operations that never get an answer (the task never completes, whatever the token), like a server that takes
        /// the request and goes quiet.
        /// </summary>
        public Func<string, bool> Hangs { get; set; } = static _ => false;

        /// <summary>Completes when an operation starts hanging.</summary>
        public TaskCompletionSource Hung { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Thrown by the next connects instead of connecting, while not null.</summary>
        public Exception? ConnectError { get; set; }

        public int Connects { get; private set; }

        public Task<IPooledLdapConnection> ConnectAsync(Credentials credentials, CancellationToken ct)
        {
            this.Connects++;
            if (this.ConnectError is { } error)
            {
                throw error;
            }
            FakeLdapConnection connection = new(this);
            this.Opened.Add(connection);
            return Task.FromResult<IPooledLdapConnection>(connection);
        }

        public void Add(string dn) => this.Entries.Add(DN.Normalize(dn));

        public bool Has(string dn) => this.Entries.Contains(DN.Normalize(dn));

        public static LdapException Error(int resultCode) => new("fake", resultCode, "fake server message");

        internal Task Run(string operation, Action apply)
        {
            if (this.Hangs(operation))
            {
                this.Hung.TrySetResult();
                return new TaskCompletionSource().Task;
            }
            (Exception? error, bool afterApply) = this.Script(operation);
            if (error is not null && !afterApply)
            {
                throw error;
            }
            apply();
            this.Applied.Add(operation);
            if (error is not null)
            {
                throw error;
            }
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeLdapConnection(FakeLdap directory) : IPooledLdapConnection
    {
        public bool Connected { get; set; } = true;

        public bool Disposed { get; private set; }

        /// <summary>Waits for the connection to be closed: the pool closes a failed one on the thread pool.</summary>
        public bool WaitClosed() => SpinWait.SpinUntil(() => this.Disposed, TimeSpan.FromSeconds(5));

        public int Pings { get; private set; }

        public Exception? PingError { get; set; }

        public Task AddAsync(LdapEntry entry, CancellationToken cancellationToken)
        {
            string names = string.Join(",", entry.GetAttributeSet().Select(static a => $"{a.Value.Name}={a.Value.Size()}"));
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
            });
        }

        public Task ModifyAsync(string dn, LdapModification[] modifications, CancellationToken cancellationToken)
        {
            string parts = string.Join(" ", modifications.Select(static m => $"{Kind(m.Op)}:{m.Attribute.Name}={m.Attribute.Size()}"));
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
                        List<string> values = next.TryGetValue(m.Attribute.Name, out List<string>? had) ? had : [];
                        switch (m.Op)
                        {
                            case LdapModification.Add:
                                if (given.Any(values.Contains))
                                {
                                    throw FakeLdap.Error(LdapException.AttributeOrValueExists);
                                }
                                values.AddRange(given);
                                break;
                            case LdapModification.Delete:
                                if (values.Count == 0 || given.Any(v => !values.Contains(v)))
                                {
                                    throw FakeLdap.Error(LdapException.NoSuchAttribute);
                                }
                                values = given.Length == 0 ? [] : [.. values.Except(given)];
                                break;
                            default:
                                values = [.. given];
                                break;
                        }
                        next[m.Attribute.Name] = values;
                    }
                    directory.Values[DN.Normalize(dn)] = next;
                }
            });
        }

        public Task<bool> HasValueAsync(string dn, string attribute, byte[] value, CancellationToken cancellationToken) =>
            Task.FromResult(directory.ValuesOf(dn, attribute).Contains(System.Text.Encoding.UTF8.GetString(value)));

        public Task<int> CountValuesAsync(string dn, string attribute, CancellationToken cancellationToken) =>
            Task.FromResult(directory.ValuesOf(dn, attribute).Count);

        public Task RenameAsync(string dn, string newRdn, string? newParent, bool deleteOldRdn, CancellationToken cancellationToken)
        {
            string newDn = $"{newRdn},{newParent ?? DN.Parent(dn)}";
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
            });
        }

        public Task<bool> ExistsAsync(string dn, CancellationToken cancellationToken) => Task.FromResult(directory.Has(dn));

        /// <summary>
        /// The entry's values as <see cref="FakeLdap.SetValues"/> gave them, of the attributes named (all for "*", none
        /// for "1.1"); null for no such entry. Scripted as "read DN", so a test can make it fail.
        /// </summary>
        public async Task<LdapEntry?> ReadAsync(string dn, string[] attributes, CancellationToken cancellationToken)
        {
            LdapEntry? entry = null;
            await directory.Run($"read {dn}", () =>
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
                        if (attributes.Contains("*") || attributes.Contains(name, StringComparer.OrdinalIgnoreCase))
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
            this.Disposed = true;
            this.Connected = false;
        }

        private static string Kind(int op) => op switch
        {
            LdapModification.Add => "add",
            LdapModification.Delete => "delete",
            _ => "replace",
        };
    }
}