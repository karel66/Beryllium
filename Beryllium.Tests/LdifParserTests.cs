using System.Text;

using Beryllium.Ldap;

namespace Beryllium.Tests
{
    public class LdifParserTests
    {
        private const string Script = """
            version: 1
            # the receiver's changes for jane

            dn: cn=jane,ou=users,o=org
            changetype: modify
            replace: title
            title: Engineer
            -
            add: mail
            mail: jane@xiam.local
            mail: j.doe@xiam.local
            -
            delete: telephoneNumber
            -



            # a new group
            dn: cn=staff,ou=groups,o=org
            changetype: add
            objectClass: groupOfNames
            cn: staff
            member: cn=jane,ou=users,o=org
            member: cn=john,ou=users,o=org

            dn: cn=old,ou=users,o=org
            changetype: delete

            dn: cn=jane,ou=users,o=org
            changetype: modrdn
            newrdn: cn=jane.doe
            deleteoldrdn: 1
            newsuperior: ou=staff,o=org
            """;

        [Fact]
        public void A_script_with_several_records_is_read_in_order()
        {
            IReadOnlyList<LdifRecord> records = LdifParser.Parse(Script);

            Assert.Equal(4, records.Count);
            Assert.Equal([1, 2, 3, 4], records.Select(static r => r.Number));
            Assert.Equal([4, 19, 26, 29], records.Select(static r => r.Line));

            LdifRecord modify = records[0];
            Assert.Equal(LdifChangeType.Modify, modify.ChangeType);
            Assert.Equal("cn=jane,ou=users,o=org", modify.Dn);
            Assert.Equal([LdifModificationKind.Replace, LdifModificationKind.Add, LdifModificationKind.Delete], modify.Modifications.Select(static m => m.Kind));
            Assert.Equal(["title", "mail", "telephoneNumber"], modify.Modifications.Select(static m => m.Attribute));
            Assert.Equal(["jane@xiam.local", "j.doe@xiam.local"], modify.Modifications[1].Values.Select(Encoding.UTF8.GetString));
            Assert.Empty(modify.Modifications[2].Values);

            LdifRecord add = records[1];
            Assert.Equal(LdifChangeType.Add, add.ChangeType);
            Assert.Equal(["objectClass", "cn", "member"], add.Attributes.Select(static a => a.Name));
            Assert.Equal(2, add.Attributes[2].Values.Count);

            Assert.Equal(LdifChangeType.Delete, records[2].ChangeType);

            LdifRecord rename = records[3];
            Assert.Equal(LdifChangeType.ModRdn, rename.ChangeType);
            Assert.Equal("cn=jane.doe", rename.NewRdn);
            Assert.True(rename.DeleteOldRdn);
            Assert.Equal("cn=jane.doe,ou=staff,o=org", rename.NewDn);
            Assert.Equal("record 4 at line 29 (cn=jane,ou=users,o=org, modrdn)", rename.ToString());
        }

        [Fact]
        public void Crlf_folded_lines_base64_and_no_version_line_are_read()
        {
            string script = "dn:: Y249asO8cmdlbixvPW9yZw==\r\nchangetype: modify\r\nreplace: description\r\ndescription: a long\r\n  folded value\r\n-\r\nreplace: photo\r\nphoto:: AAEC/w==\r\n";

            LdifRecord record = Assert.Single(LdifParser.Parse(script));

            Assert.Equal("cn=jürgen,o=org", record.Dn);
            Assert.Equal("a long folded value", Encoding.UTF8.GetString(record.Modifications[0].Values[0]));
            Assert.Equal(new byte[] { 0, 1, 2, 255 }, record.Modifications[1].Values[0]);
        }

        [Fact]
        public void A_last_record_without_a_final_dash_or_blank_line_is_read()
        {
            LdifRecord record = Assert.Single(LdifParser.Parse("dn: cn=a,o=org\nchangetype: modify\nreplace: title\ntitle: x"));

            Assert.Equal("title", Assert.Single(record.Modifications).Attribute);
        }

        [Fact]
        public void A_rename_without_newsuperior_stays_under_the_same_parent()
        {
            LdifRecord record = Assert.Single(LdifParser.Parse("dn: cn=a,ou=users,o=org\nchangetype: moddn\nnewrdn: cn=b\ndeleteoldrdn: 0\n"));

            Assert.False(record.DeleteOldRdn);
            Assert.Null(record.NewSuperior);
            Assert.Equal("cn=b,ou=users,o=org", record.NewDn);
        }

        [Theory]
        [InlineData("")]
        [InlineData("\r\n\r\n")]
        [InlineData("version: 1\n")]
        [InlineData("# nothing to do\n#  folded\n  comment\n\nversion: 1")]
        public void Blank_lines_comments_and_the_version_are_no_records(string script)
        {
            Assert.False(LdifParser.HasRecords(script));
            Assert.Empty(LdifParser.Parse(script));
        }

        [Theory]
        [InlineData("OK", 1, 1, "is not \"name: value\"")]
        [InlineData("{\"ok\":true}", 1, 1, "does not start with a dn line")]
        [InlineData("version: 2\n\ndn: cn=a,o=org\nchangetype: delete", 0, 1, "only \"version: 1\"")]
        [InlineData("dn: cn=a,o=org\ncn: a", 1, 1, "no changetype")]
        [InlineData("dn: cn=a,o=org\ncontrol: 1.2.840.113556.1.4.805 true\nchangetype: delete", 1, 2, "control lines are not supported")]
        [InlineData("dn: cn=a,o=org\nchangetype: frobnicate", 1, 2, "is not add, delete, modify, modrdn or moddn")]
        [InlineData("dn: cn=a,o=org\nchangetype: add\nphoto:< file:///c:/windows/win.ini", 1, 3, "values read from a URL")]
        [InlineData("dn: cn=a,o=org\nchangetype: add", 1, 1, "needs at least one attribute")]
        [InlineData("dn: cn=a,o=org\nchangetype: delete\n\ndn: cn=b,o=org\nchangetype: modify\nincrement: uidNumber\nuidNumber: 1\n-", 2, 6, "increment is not supported")]
        [InlineData("dn: cn=a,o=org\nchangetype: modify\nreplace: title\nmail: x\n-", 1, 4, "inside the replace of title")]
        [InlineData("dn: cn=a,o=org\nchangetype: modify\nadd: title\n-", 1, 3, "add of title has no values")]
        [InlineData("dn: cn=a,o=org\nchangetype: modrdn\nnewrdn: cn=b", 1, 1, "needs deleteoldrdn")]
        [InlineData("dn: cn=a,o=org\nchangetype: modrdn\nnewrdn: cn=b\ndeleteoldrdn: yes", 1, 4, "deleteoldrdn must be 0 or 1")]
        [InlineData("dn: cn=a,o=org\nchangetype: delete\ncn: a", 1, 3, "has nothing after the changetype")]
        [InlineData("dn: cn=a,o=org\nchangetype: add\nbad name: x", 1, 3, "is not an attribute name")]
        [InlineData(" folded\ndn: cn=a,o=org", 0, 1, "follows no line")]
        public void A_script_Beryllium_does_not_apply_is_refused_with_its_record_and_line(string script, int record, int line, string problem)
        {
            LdifFormatException ex = Assert.Throws<LdifFormatException>(() => LdifParser.Parse(script));

            Assert.Contains(problem, ex.Message);
            Assert.Equal(record, ex.Record);
            Assert.Equal(line, ex.Line);
            Assert.True(LdifParser.HasRecords(script));
        }

        [Fact]
        public void An_error_never_shows_a_value()
        {
            string script = "dn: cn=a,o=org\nchangetype: modify\nreplace: userPassword\nuserPassword: Secret-123\nmail: hidden@xiam.local\n-";

            LdifFormatException ex = Assert.Throws<LdifFormatException>(() => LdifParser.Parse(script));

            Assert.DoesNotContain("Secret-123", ex.Message);
            Assert.DoesNotContain("hidden@xiam.local", ex.Message);
            Assert.Contains("userPassword", ex.Message);
        }

        [Fact]
        public void A_bad_base64_value_is_refused_without_showing_it()
        {
            LdifFormatException ex = Assert.Throws<LdifFormatException>(() =>
                LdifParser.Parse("dn: cn=a,o=org\nchangetype: add\nuserPassword:: not*base64"));

            Assert.Contains("not valid base64", ex.Message);
            Assert.DoesNotContain("not*base64", ex.Message);
        }
    }
}