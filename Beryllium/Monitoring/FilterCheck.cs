namespace Beryllium.Monitoring
{
    /// <summary>Outcome of checking an entry against a filter's LDAP filter.</summary>
    internal enum FilterCheck
    {
        /// <summary>The entry matches (or the filter matches everything).</summary>
        Match,
        /// <summary>The entry exists and does not match.</summary>
        NoMatch,
        /// <summary>No entry at that DN any more: deleted, renamed or moved since the event.</summary>
        Gone,
        /// <summary>The entry cannot be checked (no rights, referral, ...), or the change is a delete.</summary>
        Unreadable,
    }
}