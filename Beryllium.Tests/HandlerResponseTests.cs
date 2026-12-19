using System.Text;

using Beryllium.API;
using Beryllium.Ldap;

namespace Beryllium.Tests
{
    public class HandlerResponseTests
    {
        private static readonly Func<object>[] Refused =
        [
            () => new DeleteEntry(" "),
            () => new AddEntry("cn=x", []),
            () => new ModifyEntry("cn=x", []),
            () => new RenameEntry("cn=x", ""),
            () => new RenameEntry("cn=x", "cn=y", NewSuperior: " "),
            () => new EntryAttribute("cn"),
            () => AttributeModification.Add("mail"),
            () => new HandlerResponse(new DeleteEntry("cn=x"), null!),
        ];

        private static readonly (ChangeRecord Record, string Text)[] Printed =
        [
            (
                new AddEntry("cn=x,o=org", [new EntryAttribute("objectClass", "top", "person"), new EntryAttribute("sn", "X")]),
                "dn: cn=x,o=org\nchangetype: add\nobjectClass: top\nobjectClass: person\nsn: X"
            ),
            (new DeleteEntry("cn=x,o=org"), "dn: cn=x,o=org\nchangetype: delete"),
            (
                new ModifyEntry("cn=x,o=org", [AttributeModification.Replace("title", "Engineer"), AttributeModification.Add("mail", "x@o"), AttributeModification.Delete("fax")]),
                "dn: cn=x,o=org\nchangetype: modify\nreplace: title\ntitle: Engineer\n-\nadd: mail\nmail: x@o\n-\ndelete: fax\n-"
            ),
            (
                new RenameEntry("cn=x,o=org", "cn=y", true, "ou=a,o=org"),
                "dn: cn=x,o=org\nchangetype: modrdn\nnewrdn: cn=y\ndeleteoldrdn: 1\nnewsuperior: ou=a,o=org"
            ),
            (new RenameEntry("cn=x,o=org", "cn=y", false), "dn: cn=x,o=org\nchangetype: modrdn\nnewrdn: cn=y\ndeleteoldrdn: 0"),
        ];

        public static TheoryData<int> RefusedIndexes => [.. Enumerable.Range(0, Refused.Length)];

        public static TheoryData<int> PrintedIndexes => [.. Enumerable.Range(0, Printed.Length)];

        [Fact]
        public void String_values_are_utf8()
        {
            byte[] expected = Encoding.UTF8.GetBytes("jürgen ✓");

            Assert.Equal(expected, new EntryAttribute("description", "jürgen ✓").Values[0]);
            Assert.Equal(expected, AttributeModification.Replace("description", "jürgen ✓").Values[0]);
        }

        [Theory]
        [MemberData(nameof(RefusedIndexes))]
        public void Records_without_what_they_need_are_refused(int index) =>
            Assert.Throws<ArgumentException>(Refused[index]);

        [Fact]
        public void Delete_and_replace_need_no_values()
        {
            Assert.Empty(AttributeModification.Delete("mail").Values);
            Assert.Empty(AttributeModification.Replace("mail").Values);
        }

        [Fact]
        public void The_response_copies_the_records()
        {
            List<ChangeRecord> list = [new DeleteEntry("cn=a")];
            HandlerResponse response = new(list);
            list.Add(new DeleteEntry("cn=b"));

            Assert.Single(response.Records);

            List<AttributeModification> modifications = [AttributeModification.Delete("mail")];
            ModifyEntry modify = new("cn=x", modifications);
            modifications.Add(AttributeModification.Delete("fax"));

            Assert.Single(modify.Modifications);
        }

        [Theory]
        [MemberData(nameof(PrintedIndexes))]
        public void A_record_prints_as_ldif(int index) =>
            Assert.Equal(Printed[index].Text, Printed[index].Record.ToString());

        [Theory]
        [InlineData("jürgen ✓")]
        [InlineData(" lead")]
        [InlineData("trail ")]
        [InlineData(":x")]
        [InlineData("<x")]
        [InlineData("a\nb")]
        public void Unsafe_values_are_base64(string value)
        {
            string text = new AddEntry("cn=x", [new EntryAttribute("description", value)]).ToString();

            Assert.EndsWith("\ndescription:: " + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)), text);
        }

        [Fact]
        public void Plain_values_and_dns_print_as_text()
        {
            Assert.EndsWith("\ndescription: plain", new AddEntry("cn=x", [new EntryAttribute("description", "plain")]).ToString());
            Assert.StartsWith("dn:: " + Convert.ToBase64String(Encoding.UTF8.GetBytes("cn=jürgen,o=org")) + "\n", new DeleteEntry("cn=jürgen,o=org").ToString());
        }

        [Fact]
        public void Ldif_text_round_trips_through_the_old_parser()
        {
            AddEntry add = new("cn=jürgen,o=org", [new EntryAttribute("objectClass", "top", "person"), new EntryAttribute("description", "jürgen ✓", " lead")]);
            ModifyEntry modify = new("cn=x,o=org", [AttributeModification.Replace("title", "Engineer"), AttributeModification.Add("mail", "x@o", "y@o"), AttributeModification.Delete("fax")]);
            RenameEntry rename = new("cn=x,o=org", "cn=y", false, "ou=a,o=org");
            DeleteEntry delete = new("cn=x,o=org");

            LdifRecord[] parsed = [.. LdifParser.Parse(string.Join("\n\n", new ChangeRecord[] { add, modify, rename, delete }.Select(static r => r.ToString())))];

            Assert.Equal(4, parsed.Length);

            Assert.Equal(add.Dn, parsed[0].Dn);
            Assert.Equal(LdifChangeType.Add, parsed[0].ChangeType);
            Assert.Equal(add.Attributes.Select(static a => a.Name), parsed[0].Attributes.Select(static a => a.Name));
            Assert.Equal(add.Attributes.SelectMany(static a => a.Values), parsed[0].Attributes.SelectMany(static a => a.Values));

            Assert.Equal(LdifChangeType.Modify, parsed[1].ChangeType);
            Assert.Equal(["title", "mail", "fax"], parsed[1].Modifications.Select(static m => m.Attribute));
            Assert.Equal([LdifModificationKind.Replace, LdifModificationKind.Add, LdifModificationKind.Delete], parsed[1].Modifications.Select(static m => m.Kind));
            Assert.Equal(modify.Modifications.SelectMany(static m => m.Values), parsed[1].Modifications.SelectMany(static m => m.Values));

            Assert.Equal(LdifChangeType.ModRdn, parsed[2].ChangeType);
            Assert.Equal("cn=y", parsed[2].NewRdn);
            Assert.False(parsed[2].DeleteOldRdn);
            Assert.Equal("ou=a,o=org", parsed[2].NewSuperior);

            Assert.Equal(LdifChangeType.Delete, parsed[3].ChangeType);
            Assert.Equal(delete.Dn, parsed[3].Dn);
        }

        [Fact]
        public void None_has_no_records() => Assert.Empty(HandlerResponse.None.Records);
    }
}