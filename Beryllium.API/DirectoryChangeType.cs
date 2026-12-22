namespace Beryllium.API
{
    /// <summary>What happened to the entry.</summary>
    public enum DirectoryChangeType
    {
        /// <summary>The entry was created.</summary>
        Add,

        /// <summary>The entry was deleted.</summary>
        Delete,

        /// <summary>A value of an attribute was added or removed.</summary>
        Modify,

        /// <summary>The entry was renamed or moved.</summary>
        ModDn,

        /// <summary>The entry's password was changed. The password itself is never reported.</summary>
        PasswordChange,

        /// <summary>Any other configured eDirectory event type (see <see cref="DirectoryChangeEvent.EventType"/>).</summary>
        Other,
    }
}