using System.Text;

using Beryllium.Ldap;

using static Beryllium.Tests.TestBer;

namespace Beryllium.Tests
{
    public sealed class EdirEventsTests
    {
        private static readonly byte[] ValueData = Concat(
            Str("cn=admin,o=services"), Str("cn=jdoe,ou=users,o=xiam"), Str("mail"), Str("Case Ignore String"), Str("User"),
            Timestamp(1765000000, 1, 7), Str("jdoe@example.org"), Int(3));

        [Fact]
        public void Monitor_request_encodes_count_and_specifiers()
        {
            byte[] request = EdirEvents.EncodeMonitorRequest([5, 6], EdirEventResultType.Success);

            Assert.Equal("3015020102311030060201050A01013006020106" + "0A0101", Convert.ToHexString(request));
        }

        [Fact]
        public void Value_event_with_implicit_tag_decodes_all_fields()
        {
            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int(5), Int(1), Tlv(0x82, ValueData)));

            Assert.Equal(5, e.EventType);
            Assert.Equal("AddValue", e.TypeName);
            Assert.Equal(EdirEventDataType.ValueEventData, e.DataType);
            Assert.Equal("cn=admin,o=services", e.Perpetrator);
            Assert.Equal("cn=jdoe,ou=users,o=xiam", e.Entry);
            Assert.Equal("mail", e.Attribute);
            Assert.Equal("Case Ignore String", e.Syntax);
            Assert.Equal("User", e.ClassId);
            Assert.Equal("jdoe@example.org", Encoding.UTF8.GetString(e.Value!));
            Assert.Equal(3, e.Verb);
            Assert.Equal("1765000000.1.7", e.Timestamp!.ToString());
        }

        [Fact]
        public void Value_event_wrapped_in_a_single_octet_string_is_unwrapped()
        {
            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int(5), Int(1), Tlv(0xA2, Tlv(0x04, ValueData))));

            Assert.Equal("mail", e.Attribute);
            Assert.Equal("cn=jdoe,ou=users,o=xiam", e.Entry);
        }

        [Fact]
        public void Rename_event_strips_nul_terminators()
        {
            byte[] data = Concat(Str("cn=admin,o=services\0"), Str("cn=jdoe,ou=users,o=xiam\0"), Str("User\0"),
                Timestamp(1765000000, 1, 7), Int(12), Int(0), Str("cn=jsmith\0"));

            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int(3), Int(1), Tlv(0x81, data)));

            Assert.Equal("RenameEntry", e.TypeName);
            Assert.Equal("cn=jdoe,ou=users,o=xiam", e.Entry);
            Assert.Equal("cn=jsmith", e.NewDn);
            Assert.Equal("User", e.ClassId);
        }

        [Fact]
        public void Event_without_data_decodes_types_only()
        {
            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int(7), Int(1)));

            Assert.Equal("CloseStream", e.TypeName);
            Assert.Equal(EdirEventDataType.None, e.DataType);
        }

        [Fact]
        public void Unhandled_data_type_keeps_the_tag_and_no_entry()
        {
            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int(100), Int(1), Tlv(0x83, Str("x"))));

            Assert.Equal(EdirEventDataType.GeneralEventData, e.DataType);
            Assert.Null(e.Entry);
        }

        [Fact]
        public void Long_form_lengths_are_supported()
        {
            string big = new('x', 300);
            byte[] data = Concat(Str("p"), Str("cn=a,o=b"), Str("description"), Str("s"), Str("User"),
                Timestamp(1765000000, 1, 1), Str(big), Int(1));

            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int(5), Int(1), Tlv(0x82, data)));

            Assert.Equal(big, Encoding.UTF8.GetString(e.Value!));
        }

        [Fact]
        public void Truncated_notification_throws_FormatException()
        {
            byte[] full = Tlv(0x30, Int(5), Int(1), Tlv(0x82, ValueData));

            Assert.Throws<FormatException>(() => EdirEvents.DecodeNotification(full[..^5]));
        }

        [Fact]
        public void Overflowing_four_byte_length_and_out_of_range_timestamp_throw_FormatException()
        {
            byte[] negativeLength = [0x30, 0x84, 0x80, 0x00, 0x00, 0x01, 0x00];
            Assert.Throws<FormatException>(() => EdirEvents.DecodeNotification(negativeLength));

            byte[] maxUintLength = [0x30, 0x84, 0xFF, 0xFF, 0xFF, 0xFF, 0x00];
            Assert.Throws<FormatException>(() => EdirEvents.DecodeNotification(maxUintLength));

            // 8-byte integer far past DateTimeOffset.MaxValue
            byte[] hugeSeconds = [0x02, 0x08, 0x7F, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
            byte[] badTimestamp = Tlv(0x30, hugeSeconds, Int(1), Int(1));
            byte[] badEntry = Concat(Str("cn=admin,o=x"), Str("cn=a,o=x"), Str("User"), badTimestamp, Int(1), Int(0));
            Assert.Throws<FormatException>(() => EdirEvents.DecodeNotification(Tlv(0x30, Int(1), Int(1), Tlv(0x81, badEntry))));
        }

        [Fact]
        public void General_event_strips_nul_terminators_from_entry_dns()
        {
            byte[] values = Tlv(0xA7, Str("ou=users,o=xiam\0"), Str("cn=jdoe,ou=users,o=xiam\0"), Int(9), [0x04, 0x06, 0, 0, 0, 0, 0, 0]);
            byte[] general = Concat([0x81, 0x04, 0x6B, 0x17, 0x21, 0x09], Tlv(0x85, Encoding.UTF8.GetBytes("cn=admin,o=xiam\0")), values);

            EdirEvent e = EdirEvents.DecodeNotification(Tlv(0x30, Int((int)EdirEventType.ChangePassword), Int(0), Tlv(0x63, general)));

            Assert.Equal("cn=admin,o=xiam", e.Perpetrator);
            Assert.Equal("cn=jdoe,ou=users,o=xiam", e.Entry);
        }

        [Fact]
        public void Monitor_response_lists_rejected_specifiers()
        {
            byte[] response = Tlv(0x30, Int(1), Tlv(0x31, Tlv(0x30, Int(101), Tlv(0x0A, [1]))));

            List<(int EventType, int ResultType)> rejected = EdirEvents.DecodeMonitorResponse(response);

            Assert.Equal([(101, 1)], rejected);
        }

        /// <summary>A DeleteValue on loginTime captured from eDirectory 9 (xiam.local).</summary>
        [Fact]
        public void Real_eDirectory_9_notification_decodes()
        {
            byte[] raw = Convert.FromHexString(
                "3084000000C90201060201006284000000BD0421636E3D5849414D2D6E64732C6F753D736572766572732C6F3D7365727669636573" +
                "042E636E3D61646D696E2C6F753D75736572732C6F753D61646D696E697374726174696F6E2C6F3D736572766963657304096C6F67" +
                "696E54696D65041D312E332E362E312E342E312E313436362E3131352E3132312E312E3234040D696E65744F7267506572736F6E30" +
                "840000000C02046B15D7B7020101020101040F32303236313230363231343633315A02010902010C0406000000000000");

            EdirEvent e = EdirEvents.DecodeNotification(raw);

            Assert.Equal("DeleteValue", e.TypeName);
            Assert.Equal(EdirEventDataType.ValueEventData, e.DataType);
            Assert.Equal("cn=XIAM-nds,ou=servers,o=services", e.Perpetrator);
            Assert.Equal("cn=admin,ou=users,ou=administration,o=services", e.Entry);
            Assert.Equal("loginTime", e.Attribute);
            Assert.Equal("1.3.6.1.4.1.1466.115.121.1.24", e.Syntax);
            Assert.Equal("inetOrgPerson", e.ClassId);
            Assert.Equal("20261206214631Z", Encoding.UTF8.GetString(e.Value!));
            Assert.Equal(9, e.Verb);
            Assert.Equal(new DateTimeOffset(2026, 12, 6, 21, 46, 31, TimeSpan.Zero), e.Timestamp!.Time);
        }

        [Fact]
        public void Real_eDirectory_9_ChangePassword_general_event_decodes()
        {
            // Captured from xiam.local: admin set the password of a throwaway test user over LDAP.
            byte[] raw = Convert.FromHexString(
                "3084000000B30201650201006384000000A781046B1721098202026183013684020F70852E636E3D61646D696E2C6F753D7573" +
                "6572732C6F753D61646D696E697374726174696F6E2C6F3D7365727669636573A78400000055041F6F753D656469726D6F6E" +
                "2D746573742D39636633633534342C6F3D5869616D0432636E3D7077746573742D39636633633534342C6F753D656469726D" +
                "6F6E2D746573742D39636633633534342C6F3D5869616D0201090406E191A9FEF5EA");

            EdirEvent e = EdirEvents.DecodeNotification(raw);

            Assert.Equal((int)EdirEventType.ChangePassword, e.EventType);
            Assert.Equal(EdirEventDataType.GeneralEventData, e.DataType);
            Assert.Equal("cn=admin,ou=users,ou=administration,o=services", e.Perpetrator);
            Assert.Equal("cn=pwtest-9cf3c544,ou=edirmon-test-9cf3c544,o=Xiam", e.Entry); // not the container DN
            Assert.Equal(0x6B172109, e.Timestamp!.Seconds);
            Assert.Equal(54, e.Verb);
        }

        [Fact]
        public void A_raw_value_event_is_described_without_its_bytes()
        {
            // An AddValue on a password attribute that the decoder could not read must not reach the log with its value.
            byte[] secret = Concat(Str("cn=admin,o=services"), Str("cn=jdoe,o=xiam"), Str("privateKey"), Str("secret-key-bytes"));
            byte[] raw = Tlv(0x30, Int(5), Int(1), Tlv(0x82, secret));

            string text = EdirEvents.DescribeRaw(raw, 1024);

            Assert.Equal($"AddValue, ValueEventData data, {raw.Length} bytes", text);
            Assert.DoesNotContain(Convert.ToHexString(Encoding.UTF8.GetBytes("secret")), text);
        }

        [Fact]
        public void A_general_event_and_data_whose_header_cannot_be_read_are_described_without_their_bytes()
        {
            byte[] general = Tlv(0x30, Int(101), Int(1), Tlv(0xA3, Str("secret")));
            byte[] broken = [0x30, 0x7F, 0x02];

            Assert.Equal($"ChangePassword, GeneralEventData data, {general.Length} bytes", EdirEvents.DescribeRaw(general, 1024));
            Assert.Equal("3 bytes, header not readable", EdirEvents.DescribeRaw(broken, 1024));
        }

        [Fact]
        public void Raw_data_that_holds_no_values_is_described_with_its_bytes_up_to_the_limit()
        {
            byte[] raw = Tlv(0x30, Int(19), Int(1), Tlv(0xA7, Str("module")));

            Assert.Equal($"{new EdirEvent(19, 0, EdirEventDataType.None).TypeName}, ModuleState data, {raw.Length} bytes: {Convert.ToHexString(raw, 0, 4)}",
                EdirEvents.DescribeRaw(raw, 4));
        }
    }
}