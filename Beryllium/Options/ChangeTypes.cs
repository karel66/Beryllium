namespace Beryllium.Options
{
    [Flags]
    public enum ChangeTypes
    {
        Add = 1,
        Delete = 2,
        Modify = 4,
        ModDn = 8,
        PasswordChange = 16,
        Other = 32,
        All = Add | Delete | Modify | ModDn | PasswordChange | Other,
    }
}