namespace Beryllium.Ldap
{
    /// <summary>Context tag of the data element in an event notification.</summary>
    public enum EdirEventDataType
    {
        None = 0,
        EntryEventData = 1,
        ValueEventData = 2,
        GeneralEventData = 3,
        SkulkData = 4,
        BinderyEventData = 5,
        SecurityEquivalence = 6,
        ModuleState = 7,
        NetworkAddress = 8,
        ConnectionState = 9,
        ChangeServerAddress = 10,
        ChangeConfigParam = 11,
        NoData = 12,
        StatusLog = 13,
        DebugEventData = 14,
    }
}