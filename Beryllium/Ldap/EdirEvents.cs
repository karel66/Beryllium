using System.Text;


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

    public enum EdirEventResultType
    {
        All = 0,
        Success = 1,
        Failure = 2,
    }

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

    /// <summary>
    /// DS timestamp: seconds since 1970 (UTC), replica number and per-second event counter.
    /// On DeleteValue events this is the timestamp of the value being removed, not of the removal.
    /// </summary>
    public sealed record EdirTimestamp(long Seconds, int ReplicaNumber, int EventCounter)
    {
        public DateTimeOffset Time => DateTimeOffset.FromUnixTimeSeconds(this.Seconds);

        /// <summary>Unique per replica; used as the event ID.</summary>
        public override string ToString() => $"{this.Seconds}.{this.ReplicaNumber}.{this.EventCounter}";
    }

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

    /// <summary>
    /// eDirectory LDAP Event Services ("Monitor Events") wire format.
    /// Request  (2.16.840.1.113719.1.27.100.79): SEQUENCE { INTEGER count, SET OF SEQUENCE { INTEGER eventType, ENUMERATED resultType } }
    /// Response (2.16.840.1.113719.1.27.100.80): same shape; lists the specifiers the server rejected.
    /// Notification (intermediate response, 2.16.840.1.113719.1.27.100.81):
    ///   SEQUENCE { INTEGER eventType, INTEGER resultType, [APPLICATION dataType] data OPTIONAL }
    ///   where data holds BER elements whose layout depends on dataType. Observed on eDirectory 9:
    ///   DNs are LDAP DNs, the class is the LDAP class name, the syntax is the LDAP syntax OID and
    ///   values are LDAP string representations. Value events carry two more fields after the verb
    ///   (an INTEGER and a 6-byte OCTET STRING) that are not documented and are ignored.
    /// </summary>
    public static class EdirEvents
    {
        public const string MonitorEventsRequestOid = "2.16.840.1.113719.1.27.100.79";
        public const string MonitorEventsResponseOid = "2.16.840.1.113719.1.27.100.80";
        public const string EventNotificationOid = "2.16.840.1.113719.1.27.100.81";

        public static byte[] EncodeMonitorRequest(IReadOnlyCollection<int> eventTypes, EdirEventResultType resultType)
        {
            IEnumerable<byte[]> specifiers = eventTypes.Select(type => BerWriter.Constructed(BerReader.Sequence,
            [
                BerWriter.Integer(type),
                BerWriter.Integer((int)resultType, BerReader.Enumerated),
            ]));

            return BerWriter.Constructed(BerReader.Sequence,
            [
                BerWriter.Integer(eventTypes.Count),
                BerWriter.Constructed(BerReader.Set, specifiers),
            ]);
        }

        /// <summary>Decodes the final extended response: the event types the server refused to monitor.</summary>
        public static List<(int EventType, int ResultType)> DecodeMonitorResponse(byte[]? value)
        {
            List<(int, int)> rejected = [];
            if (value is null || value.Length == 0)
            {
                return rejected;
            }

            BerReader outer = new BerReader(value).ReadSequence();
            long count = outer.ReadInteger();
            BerReader set = new(outer.ReadElement(BerReader.Set));
            for (long i = 0; i < count && set.HasMore; i++)
            {
                BerReader spec = set.ReadSequence();
                rejected.Add(((int)spec.ReadInteger(), (int)spec.ReadIntegerOrEnumerated()));
            }
            return rejected;
        }

        public static EdirEvent DecodeNotification(byte[] value)
        {
            BerReader outer = new BerReader(value).ReadSequence();
            int eventType = (int)outer.ReadInteger();
            int resultType = (int)outer.ReadIntegerOrEnumerated();
            if (!outer.HasMore)
            {
                return new EdirEvent(eventType, resultType, EdirEventDataType.None);
            }

            ReadOnlySpan<byte> content = outer.ReadElement(out byte tag);
            EdirEventDataType dataType = (EdirEventDataType)(tag & 0x1F);

            // eDirectory 9 sends the data as a constructed [APPLICATION n] element (0x60|n) whose content is
            // the field elements themselves. Other encodings wrap the fields in a single OCTET STRING;
            // unwrap only when one OCTET STRING spans the whole element.
            if ((tag & 0x20) != 0 && content.Length > 0 && content[0] == BerReader.OctetString)
            {
                BerReader probe = new(content);
                ReadOnlySpan<byte> inner = probe.ReadElement(BerReader.OctetString);
                if (!probe.HasMore)
                {
                    content = inner;
                }
            }

            BerReader data = new(content);
            return dataType switch
            {
                EdirEventDataType.EntryEventData => DecodeEntryEvent(eventType, resultType, ref data),
                EdirEventDataType.ValueEventData => DecodeValueEvent(eventType, resultType, ref data),
                EdirEventDataType.GeneralEventData => DecodeGeneralEvent(eventType, resultType, ref data),
                _ => new EdirEvent(eventType, resultType, dataType),
            };
        }

        // perpetratorDN, entry, classId, timestamp, verb, flags, newDN
        private static EdirEvent DecodeEntryEvent(int eventType, int resultType, ref BerReader data)
        {
            string perpetrator = data.ReadString();
            string entry = data.ReadString();
            string classId = data.ReadString();
            EdirTimestamp timestamp = ReadTimestamp(ref data);
            long verb = data.ReadInteger();
            long flags = data.ReadInteger();
            string? newDn = data.HasMore ? data.ReadString() : null;

            return new EdirEvent(eventType, resultType, EdirEventDataType.EntryEventData,
                perpetrator, entry, classId, timestamp, verb, flags, NullIfEmpty(newDn));
        }

        // perpetratorDN, entry, attribute, syntax, classId, timestamp, data, verb
        private static EdirEvent DecodeValueEvent(int eventType, int resultType, ref BerReader data)
        {
            string perpetrator = data.ReadString();
            string entry = data.ReadString();
            string attribute = data.ReadString();
            string syntax = data.ReadString();
            string classId = data.ReadString();
            EdirTimestamp timestamp = ReadTimestamp(ref data);
            byte[] value = data.ReadOctetString();
            long? verb = data.HasMore ? data.ReadInteger() : null;

            return new EdirEvent(eventType, resultType, EdirEventDataType.ValueEventData,
                perpetrator, entry, classId, timestamp, verb, null, null, attribute, syntax, value);
        }

        /// <summary>
        /// GeneralEventData (used by ChangePassword and other events): context-tagged fields [1] DS time (seconds),
        /// [2] milliseconds, [3] verb, [4] current process, [5] perpetrator DN, [6] integers, [7] values.
        /// Observed for ChangePassword on eDirectory 9: [7] holds the container DN, the entry DN, an INTEGER and
        /// a 6-byte OCTET STRING. The entry is taken to be the DN whose parent is also listed, else the last DN.
        /// </summary>
        private static EdirEvent DecodeGeneralEvent(int eventType, int resultType, ref BerReader data)
        {
            long? time = null, verb = null;
            string? perpetrator = null;
            List<string> names = [];
            while (data.HasMore)
            {
                ReadOnlySpan<byte> content = data.ReadElement(out byte tag);
                switch (tag)
                {
                    case 0x81: time = BerReader.DecodeInteger(content); break;
                    case 0x83: verb = BerReader.DecodeInteger(content); break;
                    case 0x85: perpetrator = BerReader.DecodeString(content); break;
                    case 0xA7:
                        BerReader values = new(content);
                        while (values.HasMore)
                        {
                            ReadOnlySpan<byte> value = values.ReadElement(out byte valueTag);
                            if (valueTag == BerReader.OctetString && TryDecodeDn(value, out string? dn))
                            {
                                names.Add(dn);
                            }
                        }
                        break;
                }
            }

            string? entry = names.LastOrDefault(n => DN.Parent(n) is { } parent && names.Any(o => DN.Comparer.Equals(o, parent)))
                            ?? names.LastOrDefault();
            return new EdirEvent(eventType, resultType, EdirEventDataType.GeneralEventData,
                NullIfEmpty(perpetrator), entry, null, time is null ? null : MakeTimestamp(time.Value, 0, 0), verb);
        }

        private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

        private static bool TryDecodeDn(ReadOnlySpan<byte> value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? dn)
        {
            dn = null;
            try
            {
                string text = StrictUtf8.GetString(value).TrimEnd('\0');
                if (!DN.LooksLikeLdapDn(text) || text.Any(char.IsControl))
                {
                    return false;
                }

                dn = text;
                return true;
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
        }

        private static EdirTimestamp ReadTimestamp(ref BerReader data)
        {
            BerReader seq = data.ReadSequence();
            return MakeTimestamp(seq.ReadInteger(), (int)seq.ReadInteger(), (int)seq.ReadInteger());
        }

        private static EdirTimestamp MakeTimestamp(long seconds, int replica, int counter)
        {
            if (seconds is < -62_135_596_800L or > 253_402_300_799L)
            {
                throw new FormatException($"Timestamp seconds ({seconds}) is out of range.");
            }

            return new EdirTimestamp(seconds, replica, counter);
        }

        private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    }
}