namespace Beryllium.API
{
    public enum DirectoryChangeType
    {
        Add,
        Delete,
        Modify,
        ModDn,
        PasswordChange,

        /// <summary>Any other configured eDirectory event type (see <see cref="DirectoryChangeEvent.EventType"/>).</summary>
        Other,
    }
}