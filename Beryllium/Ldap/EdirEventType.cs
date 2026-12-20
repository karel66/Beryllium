namespace Beryllium.Ldap
{
    /// <summary>
    /// eDirectory event types used by this service (values from the Novell LDAP event constants).
    /// Any other numeric value from the full eDirectory list may also be configured.
    /// </summary>
    public enum EdirEventType
    {
        CreateEntry = 1,
        DeleteEntry = 2,
        RenameEntry = 3,
        MoveSourceEntry = 4,
        AddValue = 5,
        DeleteValue = 6,
        CloseStream = 7,
        DeleteAttribute = 8,
        MoveDestEntry = 14,
        Login = 100,
        ChangePassword = 101,
        Logout = 102,
        RemoveEntry = 108,
        AddEntry = 168,
        ModifyEntry = 169,
        ModifyRdn = 178,
    }
}