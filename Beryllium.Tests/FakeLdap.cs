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
            });
        }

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