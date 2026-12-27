using System.Text;

using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;
using Beryllium.Options;

namespace Beryllium.Tests
{
    public sealed class EventClassifierTests
    {
        private static readonly Func<string, bool> Passwords = new BerylliumOptions { PasswordAttributes = ["userPassword", "privateKey", "publicKey"] }.IsPasswordAttribute;

        private static EdirEvent Entry(EdirEventType type, string entry, string? newDn = null) =>
            new((int)type, 1, EdirEventDataType.EntryEventData, Entry: entry, NewDn: newDn);

        private static EdirEvent Value(EdirEventType type, string attribute, string? value) =>
            new((int)type, 1, EdirEventDataType.ValueEventData, Entry: "cn=a,o=x", Attribute: attribute,
                Value: value is null ? [] : Encoding.UTF8.GetBytes(value));

        [Fact]
        public void Create_and_delete_map_to_add_and_delete()
        {
            Assert.Equal(new ClassifiedEvent(DirectoryChangeType.Add, "cn=a,o=x", null, null),
                EventClassifier.Classify(Entry(EdirEventType.CreateEntry, "cn=a,o=x"), Passwords));
            Assert.Equal(new ClassifiedEvent(DirectoryChangeType.Delete, "cn=a,o=x", null, null),
                EventClassifier.Classify(Entry(EdirEventType.DeleteEntry, "cn=a,o=x"), Passwords));
        }

        [Theory]
        [InlineData("cn=b,ou=u,o=x")] // full DN, as eDirectory 9 sends it
        [InlineData("cn=b")]          // RDN only
        public void Rename_reports_old_and_new_DN(string newName)
        {
            ClassifiedEvent c = EventClassifier.Classify(Entry(EdirEventType.RenameEntry, "cn=a,ou=u,o=x", newName), Passwords)!;
            Assert.Equal(DirectoryChangeType.ModDn, c.ChangeType);
            Assert.Equal("cn=a,ou=u,o=x", c.PreviousDn);
            Assert.Equal("cn=b,ou=u,o=x", c.Dn);
        }

        [Fact]
        public void Move_is_reported_from_MoveSourceEntry_and_MoveDestEntry_is_skipped()
        {
            // eDirectory 9: MoveDestEntry (new DN, no newDN) first, then MoveSourceEntry (old DN, newDN = new DN).
            Assert.Null(EventClassifier.Classify(Entry(EdirEventType.MoveDestEntry, "cn=a,ou=new,o=x"), Passwords));

            ClassifiedEvent c = EventClassifier.Classify(Entry(EdirEventType.MoveSourceEntry, "cn=a,ou=old,o=x", "cn=a,ou=new,o=x"), Passwords)!;
            Assert.Equal(DirectoryChangeType.ModDn, c.ChangeType);
            Assert.Equal("cn=a,ou=old,o=x", c.PreviousDn);
            Assert.Equal("cn=a,ou=new,o=x", c.Dn);

            Assert.Null(EventClassifier.Classify(Entry(EdirEventType.MoveSourceEntry, "cn=a,ou=old,o=x"), Passwords));
        }

        [Fact]
        public void Value_events_carry_the_single_value()
        {
            ClassifiedEvent add = EventClassifier.Classify(Value(EdirEventType.AddValue, "telephoneNumber", "+1"), Passwords)!;
            Assert.Equal(DirectoryChangeType.Modify, add.ChangeType);
            Assert.Equal("telephoneNumber", add.Attribute!.Attribute);
            Assert.Equal(AttributeChangeKind.Added, add.Attribute.Kind);
            Assert.Equal(["+1"], add.Attribute.AddedValues);
            Assert.Empty(add.Attribute.RemovedValues);

            ClassifiedEvent delete = EventClassifier.Classify(Value(EdirEventType.DeleteValue, "telephoneNumber", "+1"), Passwords)!;
            Assert.Equal(AttributeChangeKind.Removed, delete.Attribute!.Kind);
            Assert.Equal(["+1"], delete.Attribute.RemovedValues);

            ClassifiedEvent all = EventClassifier.Classify(Value(EdirEventType.DeleteAttribute, "telephoneNumber", null), Passwords)!;
            Assert.Equal(AttributeChangeKind.Removed, all.Attribute!.Kind);
            Assert.Empty(all.Attribute.RemovedValues);
            Assert.Empty(all.Attribute.AddedValues);
        }

        [Fact]
        public void Binary_values_are_base64()
        {
            EdirEvent e = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData,
                Entry: "cn=a,o=x", Attribute: "GUID", Value: [0x00, 0xFF, 0x10]);
            Assert.Equal("base64:AP8Q", EventClassifier.Classify(e, Passwords)!.Attribute!.AddedValues[0]);

            // Even when all bytes of an Octet String (e.g. GUID) happen to be printable ASCII, binary syntax stays base64.
            EdirEvent printableGuid = new((int)EdirEventType.AddValue, 1, EdirEventDataType.ValueEventData,
                Entry: "cn=a,o=x", Attribute: "GUID", Syntax: "1.3.6.1.4.1.1466.115.121.1.40",
                Value: Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOP"));
            Assert.Equal("base64:" + Convert.ToBase64String(Encoding.ASCII.GetBytes("ABCDEFGHIJKLMNOP")),
                EventClassifier.Classify(printableGuid, Passwords)!.Attribute!.AddedValues[0]);

            // A single NUL byte stays base64, while a NUL-terminated string value is decoded as text.
            Assert.Equal("base64:AA==", ValueFormatter.Format([0x00]));
            Assert.Equal("jdoe@example.org", ValueFormatter.Format(Encoding.UTF8.GetBytes("jdoe@example.org\0")));
        }

        [Theory]
        [InlineData("userPassword")]
        [InlineData("userPassword;binary")]
        [InlineData("userPassword ;binary")]
        [InlineData("PRIVATEKEY")]
        [InlineData("PRIVATEKEY;binary")]
        [InlineData("publicKey")]
        [InlineData("2.5.4.35")]
        [InlineData("2.5.4.35;binary")]
        public void Value_events_on_password_attributes_are_never_reported(string attribute)
        {
            Assert.Null(EventClassifier.Classify(Value(EdirEventType.AddValue, attribute, "secret"), Passwords));
            Assert.Null(EventClassifier.Classify(Value(EdirEventType.DeleteValue, attribute, "secret"), Passwords));
        }

        [Fact]
        public void ChangePassword_is_a_password_change_without_values()
        {
            ClassifiedEvent c = EventClassifier.Classify(new EdirEvent((int)EdirEventType.ChangePassword, 0, EdirEventDataType.GeneralEventData, Entry: "cn=a,o=x"), Passwords)!;
            Assert.Equal(DirectoryChangeType.PasswordChange, c.ChangeType);
            Assert.Null(c.Attribute);
        }

        [Fact]
        public void Events_without_an_entry_and_unknown_types()
        {
            Assert.Null(EventClassifier.Classify(new EdirEvent((int)EdirEventType.AddValue, 1, EdirEventDataType.None), Passwords));
            Assert.Equal(DirectoryChangeType.Other,
                EventClassifier.Classify(new EdirEvent((int)EdirEventType.Login, 1, EdirEventDataType.GeneralEventData, Entry: "cn=a,o=x"), Passwords)!.ChangeType);
        }
    }
}