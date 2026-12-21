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
        public string TypeName => FormatTypeName(this.EventType);

        /// <summary>The name of an event type for the log: <c>AddValue</c>, or <c>Event123</c> for one without a name.</summary>
        internal static string FormatTypeName(int eventType)
        {
            return Enum.IsDefined(typeof(EdirEventType), eventType) ? ((EdirEventType)eventType).ToString() : $"Event{eventType}";
        }
    }
}