using System.Text;

using Beryllium.API;

namespace Beryllium.Tests
{
    /// <summary>
    /// A test handler for the users filter: it answers a change to a user's <c>groupMembership</c> with LDIF that makes
    /// each group's <c>member</c> follow, so a group added to the user gets the user as a member and a group removed
    /// loses it. eDirectory keeps the two sides apart over LDAP: writing <c>groupMembership</c> does not touch the group.
    /// It returns null when there is nothing to write. Other attributes, deletes and renames are left alone: eDirectory
    /// itself drops or renames the member values of a deleted or renamed user.
    /// </summary>
    internal sealed class GroupMembershipResponder : IDirectoryChangeHandler
    {
        public const string Attribute = "groupMembership";

        private readonly List<string> _scripts = [];
        private readonly Lock _lock = new();
        private int _calls;

        /// <summary>Changes handed over.</summary>
        public int Calls => Volatile.Read(ref this._calls);

        /// <summary>The LDIF scripts returned so far, in order.</summary>
        public IReadOnlyList<string> Scripts
        {
            get
            {
                lock (this._lock)
                {
                    return [.. this._scripts];
                }
            }
        }

        /// <summary>The LDIF that brings the groups in line with <paramref name="change"/>, or null when there is none.</summary>
        public static string? Script(DirectoryChangeEvent change)
        {
            if (change.ChangeType is not (DirectoryChangeType.Add or DirectoryChangeType.Modify))
            {
                return null;
            }

            StringBuilder ldif = new();
            foreach (AttributeChange attribute in change.AttributeChanges)
            {
                if (!string.Equals(attribute.Attribute, Attribute, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // DeleteAttribute comes without values; the DeleteValue events before it name the groups.
                foreach (string group in attribute.RemovedValues)
                {
                    Record(ldif, group, "delete", change.Dn);
                }
                foreach (string group in attribute.AddedValues)
                {
                    Record(ldif, group, "add", change.Dn);
                }
            }
            return ldif.Length == 0 ? null : "version: 1" + "\n" + ldif;
        }

        public Task<string?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this._calls);
            string? script = Script(change);
            if (script is not null)
            {
                lock (this._lock)
                {
                    this._scripts.Add(script);
                }
            }
            return Task.FromResult(script);
        }

        private static void Record(StringBuilder ldif, string group, string operation, string user)
        {
            ldif.Append('\n');
            Line(ldif, "dn", group);
            ldif.Append("changetype: modify\n").Append(operation).Append(": member\n");
            Line(ldif, "member", user);
            ldif.Append("-\n");
        }

        /// <summary>One <c>name: value</c> line, base64 (<c>name:: ...</c>) when the value is not a plain LDIF string.</summary>
        private static void Line(StringBuilder ldif, string name, string value)
        {
            bool plain = value.Length > 0 && value[0] is not (' ' or ':' or '<') && value[^1] != ' '
                && value.All(static c => c is > '\0' and < '\u0080' and not '\r' and not '\n');
            ldif.Append(name).Append(plain ? ": " + value : ":: " + Convert.ToBase64String(Encoding.UTF8.GetBytes(value))).Append('\n');
        }
    }
}