using System.Text;

using Beryllium.API;

namespace Beryllium.Tests
{
    public sealed class SourceChangesTests
    {
        private const string Jane = "cn=jane,ou=users,o=org";
        private const string Staff = "cn=staff,o=org";
        private const string New = "cn=new,o=org";

        /// <summary>One call of each attribute function, and the modification it must give.</summary>
        private static readonly (string Name, Func<SourceEntry, SourceEntry> Call, ModificationKind Kind, byte[][] Values)[] AttributeCalls =
        [
            ("add a text value", static e => e.AddAttribute("mail", "ä"), ModificationKind.Add, ["ä"u8.ToArray()]),
            ("add text values", static e => e.AddAttribute("mail", "a", "b"), ModificationKind.Add, ["a"u8.ToArray(), "b"u8.ToArray()]),
            ("add a list of text values", static e => e.AddAttribute("mail", new List<string> { "a", "b" }), ModificationKind.Add, ["a"u8.ToArray(), "b"u8.ToArray()]),
            ("add a binary value", static e => e.AddAttribute("mail", new byte[] { 0, 255 }), ModificationKind.Add, [[0, 255]]),
            ("add binary values", static e => e.AddAttribute("mail", new byte[][] { [1], [2] }), ModificationKind.Add, [[1], [2]]),
            ("set a text value", static e => e.SetAttribute("mail", "ä"), ModificationKind.Replace, ["ä"u8.ToArray()]),
            ("set text values", static e => e.SetAttribute("mail", "a", "b"), ModificationKind.Replace, ["a"u8.ToArray(), "b"u8.ToArray()]),
            ("set a binary value", static e => e.SetAttribute("mail", new byte[] { 0, 255 }), ModificationKind.Replace, [[0, 255]]),
            ("delete a text value", static e => e.DeleteAttributeValue("mail", "ä"), ModificationKind.Delete, ["ä"u8.ToArray()]),
            ("delete a binary value", static e => e.DeleteAttributeValue("mail", new byte[] { 0, 255 }), ModificationKind.Delete, [[0, 255]]),
            ("delete the attribute", static e => e.DeleteAttribute("mail"), ModificationKind.Replace, []),
        ];

        /// <summary>Every call that writes or gives an object to write with, on objects made before.</summary>
        private static readonly Action<SourceChanges, SourceEntry, NewSourceEntry>[] Writes =
        [
            static (s, _, _) => s.SetAttribute("title", "x"),
            static (s, _, _) => s.RenameObject("cn=x"),
            static (s, _, _) => s.MoveObject("o=x"),
            static (s, _, _) => s.DeleteObject(),
            static (s, _, _) => s.Entry("cn=x"),
            static (s, _, _) => s.AddObject("cn=x", "person"),
            static (s, _, _) => s.WriteBackRecord(new DeleteEntry("cn=x")),
            static (_, other, _) => other.SetAttribute("title", "x"),
            static (_, _, created) => created.SetAttribute("title", "x"),
            static (_, _, created) => created.AddAttribute("title", "x"),
        ];

        /// <summary>Calls with a mistake in them.</summary>
        private static readonly Action<SourceChanges, NewSourceEntry>[] Mistakes =
        [
            static (s, _) => s.SetAttribute("a:b", "x"),
            static (s, _) => s.DeleteAttribute(" "),
            static (s, _) => s.AddAttribute("title", Array.Empty<string>()),
            static (s, _) => s.SetAttribute("title", Array.Empty<string>()),
            static (s, _) => s.DeleteAttributeValue("title", Array.Empty<string>()),
            static (s, _) => s.AddAttribute("title", Array.Empty<byte[]>()),
            static (s, _) => s.SetAttribute("title", Array.Empty<byte[]>()),
            static (s, _) => s.DeleteAttributeValue("title", Array.Empty<byte[]>()),
            static (s, _) => s.SetAttribute("title", (string)null!),
            static (s, _) => s.SetAttribute("title", (byte[])null!),
            static (s, _) => s.SetAttribute("title", (IEnumerable<string>)null!),
            static (s, _) => s.SetAttribute("title", "x", null!),
            static (s, _) => s.Entry(null!),
            static (s, _) => s.Entry(" "),
            static (s, _) => s.AddObject("", "person"),
            static (s, _) => s.AddObject("cn=x", null!),
            static (s, _) => s.AddObject("cn=x", " "),
            static (s, _) => s.RenameObject("jd"),
            static (s, _) => s.RenameObject(null!),
            static (s, _) => s.MoveObject(null!),
            static (s, _) => s.MoveObject(" "),
            static (s, _) => s.MoveObject(null!, "cn=jd"),
            static (s, _) => s.MoveObject("o=x", null!),
            static (s, _) => s.MoveObject("o=x", "jd"),
            static (s, _) => s.Entry("cn=a\\").MoveObject("o=x"), // nothing follows the '\', so there is no name to keep
            static (s, _) => s.WriteBackRecord(null!),
            static (_, created) => created.SetAttribute("sn", Array.Empty<string>()),
            static (_, created) => created.AddAttribute("a:b", "x"),
        ];

        public static TheoryData<string> AttributeCallNames => [.. AttributeCalls.Select(static c => c.Name)];

        public static TheoryData<int> WriteIndexes => [.. Enumerable.Range(0, Writes.Length)];

        public static TheoryData<int> MistakeIndexes => [.. Enumerable.Range(0, Mistakes.Length)];

        /// <summary>The records the script writes for Jane's event, as text such as <c>modify cn=a: Replace sn=x; Add mail=y,z</c>.</summary>
        private static string[] Written(Action<SourceChanges> script, string dn = Jane)
        {
            SourceChanges source = new(dn);
            script(source);
            return [.. source.Close()?.Records.Select(Show) ?? []];
        }

        private static string Show(ChangeRecord record) => $"{record.ChangeType} {record.Dn}" + record switch
        {
            ModifyEntry modify => ": " + string.Join("; ", modify.Modifications.Select(static m => $"{m.Kind} {m.Attribute}={Text(m.Values)}")),
            AddEntry add => ": " + string.Join("; ", add.Attributes.Select(static a => $"{a.Name}={Text(a.Values)}")),
            RenameEntry rename => $": {rename.NewRdn} under {rename.NewSuperior ?? "same"}, old RDN {(rename.DeleteOldRdn ? "deleted" : "kept")}",
            _ => "",
        };

        private static string Text(IEnumerable<byte[]> values) => string.Join(",", values.Select(Encoding.UTF8.GetString));

        [Theory]
        [MemberData(nameof(AttributeCallNames))]
        public void Attribute_functions_give_the_modification_they_name(string name)
        {
            (_, Func<SourceEntry, SourceEntry> call, ModificationKind kind, byte[][] values) = AttributeCalls.Single(c => c.Name == name);

            foreach (string dn in new[] { Jane, Staff })
            {
                SourceChanges source = new(Jane);
                SourceEntry entry = source.Entry(dn);
                Assert.Same(entry, call(entry));

                ModifyEntry modify = Assert.IsType<ModifyEntry>(Assert.Single(source.Close()!.Records));
                Assert.Equal(dn, modify.Dn);
                AttributeModification modification = Assert.Single(modify.Modifications);
                Assert.Equal((kind, "mail"), (modification.Kind, modification.Attribute));
                Assert.Equal(values, modification.Values);
            }
        }

        [Fact]
        public void Consecutive_changes_to_one_entry_are_one_modify()
        {
            string[] written = Written(static s =>
            {
                _ = s.SetAttribute("title", "Engineer").AddAttribute("mail", "a", "b");
                _ = s.DeleteAttribute("fax");
                _ = s.Entry(Staff).AddAttribute("member", Jane);
                _ = s.Entry(Staff.ToUpperInvariant()).SetAttribute("description", "x");
                _ = s.SetAttribute("title", "b");
            });

            Assert.Equal(
            [
                $"modify {Jane}: Replace title=Engineer; Add mail=a,b; Replace fax=",
                $"modify {Staff}: Add member={Jane}; Replace description=x",
                $"modify {Jane}: Replace title=b",
            ], written);
        }

        [Fact]
        public void A_record_given_as_it_is_is_not_grouped_with_the_calls_around_it()
        {
            ModifyEntry own = new(Jane, [AttributeModification.Replace("title", "own")]);
            SourceChanges source = new(Jane);

            _ = source.SetAttribute("title", "a");
            Assert.Same(source, source.WriteBackRecord(own));
            _ = source.SetAttribute("title", "b");

            IReadOnlyList<ChangeRecord> records = source.Close()!.Records;
            Assert.Equal([$"modify {Jane}: Replace title=a", $"modify {Jane}: Replace title=own", $"modify {Jane}: Replace title=b"], records.Select(Show));
            Assert.Same(own, records[1]);
        }

        [Fact]
        public void A_new_object_takes_attributes_until_the_event_ends_and_keeps_its_place()
        {
            string[] written = Written(static s =>
            {
                NewSourceEntry created = s.AddObject(New, "inetOrgPerson").SetAttribute("sn", "New").AddAttribute("mail", "a", "b");
                Assert.Equal(New, created.Dn);
                _ = s.Entry(Staff).AddAttribute("member", created.Dn);
                _ = created.AddAttribute("mail", "c").AddAttribute("photo", "p"u8.ToArray());
                _ = s.Entry(Staff).SetAttribute("description", "x");
            });

            Assert.Equal(
            [
                $"add {New}: objectClass=inetOrgPerson; sn=New; mail=a,b; mail=c; photo=p",
                $"modify {Staff}: Add member={New}; Replace description=x",
            ], written);
        }

        [Fact]
        public void Setting_an_attribute_of_a_new_object_replaces_what_it_was_given()
        {
            string[] written = Written(static s => s.AddObject(New, "person")
                .SetAttribute("sn", "a").AddAttribute("mail", "a").AddAttribute("mail", "b")
                .SetAttribute("SN", "b").SetAttribute("mail", "c"u8.ToArray()));

            Assert.Equal([$"add {New}: objectClass=person; SN=b; mail=c"], written);
        }

        [Fact]
        public void Changes_to_a_new_object_by_its_DN_are_a_modify_after_it()
        {
            string[] written = Written(static s =>
            {
                _ = s.AddObject(New, "person");
                _ = s.Entry(New).SetAttribute("title", "x");
            });

            Assert.Equal([$"add {New}: objectClass=person", $"modify {New}: Replace title=x"], written);
        }

        [Fact]
        public void Delete_rename_and_move_give_their_records()
        {
            Assert.Equal([$"delete {Jane}"], Written(static s => s.DeleteObject()));
            Assert.Equal([$"delete {Staff}"], Written(static s => s.Entry(Staff).DeleteObject()));
            Assert.Equal([$"modrdn {Jane}: cn=jd under same, old RDN deleted"], Written(static s => s.RenameObject("cn=jd")));
            Assert.Equal([$"modrdn {Jane}: cn=jane under ou=x,o=org, old RDN deleted"], Written(static s => s.MoveObject("ou=x,o=org")));
            Assert.Equal([$"modrdn {Staff}: cn=s under ou=x,o=org, old RDN deleted"], Written(static s => s.Entry(Staff).MoveObject("ou=x,o=org", "cn=s")));
        }

        [Theory]
        [InlineData(Jane, "cn=jd", null, "cn=jd,ou=users,o=org")]
        [InlineData(@"cn=Doe\, Jane,ou=users,o=org", null, "ou=x,o=org", @"cn=Doe\, Jane,ou=x,o=org")]
        [InlineData(@"cn=a\\,ou=users,o=org", null, "ou=x,o=org", @"cn=a\\,ou=x,o=org")]
        [InlineData(@"cn=a\ , ou=users,o=org", null, "o=x", @"cn=a\ ,o=x")]
        [InlineData(@"cn=a,ou=R\,D,o=org", "cn=b", null, @"cn=b,ou=R\,D,o=org")]
        [InlineData("cn=a , ou=users,o=org", "cn=b", null, "cn=b,ou=users,o=org")]
        [InlineData("o=org", "o=new", null, "o=new")]
        [InlineData(Jane, "cn=jd", "ou=x,o=org", "cn=jd,ou=x,o=org")]
        public void After_a_rename_or_move_an_entry_has_its_new_DN(string dn, string? newRdn, string? newSuperior, string expected)
        {
            foreach (string eventDn in new[] { dn, "cn=event,o=org" })
            {
                string[] written = Written(s =>
                {
                    SourceEntry entry = s.Entry(dn);
                    _ = (newRdn, newSuperior) switch
                    {
                        (not null, not null) => entry.MoveObject(newSuperior, newRdn),
                        (not null, null) => entry.RenameObject(newRdn),
                        _ => entry.MoveObject(newSuperior!),
                    };
                    Assert.Equal(expected, entry.Dn);
                    _ = entry.SetAttribute("title", "x");
                }, eventDn);

                Assert.Equal(2, written.Length);
                Assert.Equal($"modify {expected}: Replace title=x", written[1]);
            }
        }

        [Fact]
        public void The_events_own_DN_gives_the_events_entry_as_long_as_it_has_it()
        {
            SourceChanges source = new(Jane);

            Assert.Same(source, source.Entry(Jane.ToUpperInvariant()));
            _ = source.MoveObject("ou=x,o=org");

            Assert.NotSame(source, source.Entry(Jane)); // another entry may have taken the name
            Assert.Equal(Jane, source.Entry(Jane).Dn);
            Assert.Same(source, source.Entry("cn=jane,ou=x,o=org"));
        }

        [Theory]
        [MemberData(nameof(MistakeIndexes))]
        public void A_mistake_is_refused_and_leaves_the_other_changes_alone(int index)
        {
            string[] written = Written(s =>
            {
                NewSourceEntry created = s.AddObject(New, "person").SetAttribute("sn", "a");
                _ = s.SetAttribute("title", "a");
                _ = Assert.ThrowsAny<ArgumentException>(() => Mistakes[index](s, created));
                _ = s.SetAttribute("sn", "b");
            });

            Assert.Equal([$"add {New}: objectClass=person; sn=a", $"modify {Jane}: Replace title=a; Replace sn=b"], written);
        }

        [Fact]
        public void A_blank_event_DN_is_refused()
        {
            Assert.Throws<ArgumentException>(static () => new SourceChanges(" "));
        }

        [Theory]
        [MemberData(nameof(WriteIndexes))]
        public void After_the_end_nothing_can_be_written(int index)
        {
            SourceChanges source = new(Jane);
            SourceEntry other = source.Entry(Staff);
            NewSourceEntry created = source.AddObject(New, "person");
            HandlerResponse? response = source.Close();

            _ = Assert.Throws<InvalidOperationException>(() => Writes[index](source, other, created));

            Assert.Same(response, source.Close());
            Assert.Equal([$"add {New}: objectClass=person"], response!.Records.Select(Show));
            Assert.Equal((Jane, Staff), (source.Dn, other.Dn));
        }

        [Fact]
        public void Without_changes_the_response_is_null()
        {
            SourceChanges source = new(Jane);
            _ = source.Entry(Staff);

            Assert.Null(source.Close());
            Assert.Null(source.Close());
        }

        [Fact]
        public async Task Parallel_tasks_lose_no_change()
        {
            SourceChanges source = new(Jane);
            NewSourceEntry created = source.AddObject(New, "person");

            await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(() =>
            {
                _ = source.AddAttribute("mail", $"{i}");
                _ = source.Entry($"cn={i}").SetAttribute("title", "x");
                _ = created.AddAttribute("mail", $"{i}");
            }, TestContext.Current.CancellationToken)));

            IReadOnlyList<ChangeRecord> records = source.Close()!.Records;
            Assert.Equal(201, Assert.IsType<AddEntry>(records[0]).Attributes.Count);
            Assert.Equal(200, records.OfType<ModifyEntry>().Where(static r => r.Dn == Jane).SelectMany(static r => r.Modifications).Count());
            Assert.Equal(200, records.OfType<ModifyEntry>().Where(static r => r.Dn != Jane).Select(static r => r.Dn).Distinct().Count());
        }
    }
}