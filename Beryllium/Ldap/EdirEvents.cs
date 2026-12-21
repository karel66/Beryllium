using System.Text;

namespace Beryllium.Ldap
{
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
            EdirEventDataType dataType = (EdirEventDataType)(tag & BerReader.TagNumberMask);

            // eDirectory 9 sends the data as a constructed [APPLICATION n] element (0x60|n) whose content is
            // the field elements themselves. Other encodings wrap the fields in a single OCTET STRING;
            // unwrap only when one OCTET STRING spans the whole element.
            if ((tag & BerReader.ConstructedBit) != 0 && content.Length > 0 && content[0] == BerReader.OctetString)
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

        /// <summary>
        /// Describes a notification that was not decoded, or not fully, for the log: its event and data type, its length
        /// and, only for data that holds no attribute or object values, its first <paramref name="maxBytes"/> bytes in hex.
        /// Value and general event data, bindery and debug data, and data whose header cannot be read may hold a password
        /// attribute's value (an AddValue on privateKey, say), which is never logged, so their bytes are left out.
        /// </summary>
        internal static string DescribeRaw(byte[] value, int maxBytes)
        {
            string kind;
            EdirEventDataType? dataType = null;
            try
            {
                BerReader outer = new BerReader(value).ReadSequence();
                string typeName = EdirEvent.FormatTypeName((int)outer.ReadInteger());
                _ = outer.ReadIntegerOrEnumerated();
                if (outer.HasMore)
                {
                    _ = outer.ReadElement(out byte tag);
                    dataType = (EdirEventDataType)(tag & BerReader.TagNumberMask);
                }
                kind = dataType is { } type ? $"{typeName}, {type} data" : $"{typeName}, no data";
            }
            catch (FormatException)
            {
                return $"{value.Length} bytes, header not readable";
            }

            string text = $"{kind}, {value.Length} bytes";
            return dataType is EdirEventDataType.ValueEventData or EdirEventDataType.GeneralEventData
                or EdirEventDataType.BinderyEventData or EdirEventDataType.DebugEventData
                ? text
                : $"{text}: {Convert.ToHexString(value, 0, Math.Min(value.Length, maxBytes))}";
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

        // Tags of the GeneralEventData fields read here: context-specific (0x80) plus the field's number, and 0x20 when constructed.
        private const byte GeneralTimeTag = 0x81;
        private const byte GeneralVerbTag = 0x83;
        private const byte GeneralPerpetratorTag = 0x85;
        private const byte GeneralValuesTag = 0xA7;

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
                    case GeneralTimeTag:
                        time = BerReader.DecodeInteger(content);
                        break;
                    case GeneralVerbTag:
                        verb = BerReader.DecodeInteger(content);
                        break;
                    case GeneralPerpetratorTag:
                        perpetrator = BerReader.DecodeString(content);
                        break;
                    case GeneralValuesTag:
                        BerReader values = new(content);
                        while (values.HasMore)
                        {
                            ReadOnlySpan<byte> value = values.ReadElement(out byte valueTag);
                            if (valueTag == BerReader.OctetString && TryDecodeDn(value, out string? name))
                            {
                                names.Add(name);
                            }
                        }
                        break;
                }
            }

            string? entry = names.LastOrDefault(dn => DN.Parent(dn) is { } parent && names.Any(otherDn => DN.Comparer.Equals(otherDn, parent)))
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
            return seconds is < -62_135_596_800L or > 253_402_300_799L
                ? throw new FormatException($"Timestamp seconds ({seconds}) is out of range.")
                : new EdirTimestamp(seconds, replica, counter);
        }

        private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;
    }
}