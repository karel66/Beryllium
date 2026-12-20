using System.Text;

using Beryllium.API;

namespace Beryllium.Tests
{
    public sealed class HandlerResponseTests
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

        [Theory]
        [InlineData("a:b")]
        [InlineData("cn\n")]
        [InlineData("a\rb")]
        [InlineData("a\0b")]
        [InlineData(" cn")]
        [InlineData("cn ")]
        [InlineData("-")]
        [InlineData("#x")]
        [InlineData("-cn")]
        public void Attribute_names_that_break_ldif_are_refused(string name)
        {
            Assert.Throws<ArgumentException>(() => new EntryAttribute(name, "x"));
            Assert.Throws<ArgumentException>(() => AttributeModification.Replace(name, "x"));
        }

        [Theory]
        [InlineData("cn=jane,ou=users")]
        [InlineData("jane")]
        [InlineData("cn=a;cn=b")]
        [InlineData("cn=jane\\")]
        [InlineData("cn=jane\\\\\\")]
        [InlineData("=jane")]
        [InlineData("cn=")]
        [InlineData("cn=jane+")]
        [InlineData("cn=jane+=x")]
        [InlineData("cn=jane+uid=")]
        [InlineData("-cn=jane")]
        [InlineData("c n=jane")]
        [InlineData("cn= ")]
        [InlineData("cn=  ")]
        [InlineData("cn= +uid=7")]
        [InlineData("cn=jane\r\nchangetype: delete")]
        [InlineData("cn=jane\n")]
        [InlineData("cn=ja\0ne")]
        public void A_new_rdn_that_is_not_one_rdn_is_refused(string rdn) =>
            Assert.Throws<ArgumentException>(() => new RenameEntry("cn=x,o=org", rdn));

        [Theory]
        [InlineData(@"cn=Doe\, Jane")]
        [InlineData(@"cn=\ ")]
        [InlineData("cn=jane+uid=7")]
        [InlineData("2.5.4.3=jane")]
        [InlineData(@"cn=jane\\")]
        [InlineData(@"cn=a\=b")]
        [InlineData(@"cn=a\2Cb")]
        public void A_new_rdn_may_have_escaped_commas_and_several_values(string rdn) =>
            Assert.Equal(rdn, new RenameEntry("cn=x,o=org", rdn).NewRdn);

        [Theory]
        [InlineData("2.5.4.3")]
        [InlineData("cn;lang-en")]
        public void Attribute_names_may_be_oids_and_have_options(string name) =>
            Assert.Equal(name, new EntryAttribute(name, "x").Name);

        [Fact]
        public void Attribute_names_may_have_inner_spaces()
        {
            Assert.Equal("Login Disabled", new EntryAttribute("Login Disabled", "x").Name);
            Assert.Equal("Login Disabled", AttributeModification.Replace("Login Disabled", "x").Attribute);
        }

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
        [InlineData("a\rb")]
        [InlineData("a\0b")]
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
        public void Empty_values_print_as_text() =>
            Assert.EndsWith("\ndescription: ", new AddEntry("cn=x", [new EntryAttribute("description", "")]).ToString());

        [Fact]
        public void Bytes_that_are_not_utf8_print_as_their_base64()
        {
            byte[] value = [0xFF, 0x00];

            Assert.EndsWith("\ndescription:: /wA=", new AddEntry("cn=x", [new EntryAttribute("description", [value])]).ToString());
        }

        [Fact]
        public void None_has_no_records() => Assert.Empty(HandlerResponse.None.Records);
    }
}