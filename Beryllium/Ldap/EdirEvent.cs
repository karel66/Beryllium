namespace Beryllium.Ldap
{
    /// <summary>One decoded eDirectory event. Entry and value fields are null for other data types.</summary>
    public sealed record EdirEvent(
        int EventType,
        int ResultType,
        EdirEventDataType DataType,
        string? Perpetrator = null,
        string? Entry = null,
        string? ClassId = null,
        EdirTimestamp? Timestamp = null,
        long? Verb = null,
        long? Flags = null,
        string? NewDn = null,
        string? Attribute = null,
        string? Syntax = null,
        byte[]? Value = null)
    {
        public string TypeName => Enum.IsDefined(typeof(EdirEventType), this.EventType)
            ? ((EdirEventType)this.EventType).ToString()
            : $"Event{this.EventType}";
    }
}