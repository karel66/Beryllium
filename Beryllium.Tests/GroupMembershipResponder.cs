using Beryllium.API;

namespace Beryllium.Tests
{
    /// <summary>
    /// A test handler for the users filter: it answers a change to a user's <c>groupMembership</c> with records that make
    /// each group's <c>member</c> follow, so a group added to the user gets the user as a member and a group removed
    /// loses it. eDirectory keeps the two sides apart over LDAP: writing <c>groupMembership</c> does not touch the group.
    /// It returns null when there is nothing to write. Other attributes, deletes and renames are left alone: eDirectory
    /// itself drops or renames the member values of a deleted or renamed user.
    /// </summary>
    internal sealed class GroupMembershipResponder : IDirectoryChangeHandler
    {
        public const string Attribute = "groupMembership";

        private readonly List<HandlerResponse> _responses = [];
        private readonly Lock _lock = new();
        private int _calls;

        /// <summary>Changes handed over.</summary>
        public int Calls => Volatile.Read(ref this._calls);

        /// <summary>The responses returned so far, in order.</summary>
        public IReadOnlyList<HandlerResponse> Responses
        {
            get
            {
                lock (this._lock)
                {
                    return [.. this._responses];
                }
            }
        }

        /// <summary>The response that brings the groups in line with <paramref name="change"/>, or null when there is none.</summary>
        public static HandlerResponse? Response(DirectoryChangeEvent change)
        {
            if (change.ChangeType is not (DirectoryChangeType.Add or DirectoryChangeType.Modify))
            {
                return null;
            }

            List<ChangeRecord> records = [];
            foreach (AttributeChange attribute in change.AttributeChanges)
            {
                if (!string.Equals(attribute.Attribute, Attribute, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // DeleteAttribute comes without values; the DeleteValue events before it name the groups.
                foreach (string group in attribute.RemovedValues)
                {
                    records.Add(new ModifyEntry(group, [AttributeModification.Delete("member", change.Dn)]));
                }
                foreach (string group in attribute.AddedValues)
                {
                    records.Add(new ModifyEntry(group, [AttributeModification.Add("member", change.Dn)]));
                }
            }
            return records.Count == 0 ? null : new HandlerResponse(records);
        }

        public Task<HandlerResponse?> HandleAsync(DirectoryChangeEvent change, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref this._calls);
            HandlerResponse? response = Response(change);
            if (response is not null)
            {
                lock (this._lock)
                {
                    this._responses.Add(response);
                }
            }
            return Task.FromResult(response);
        }
    }
}