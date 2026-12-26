using Beryllium.API;
using Beryllium.Tests.Doubles;

namespace Beryllium.Tests
{
    public sealed class HandlerBaseTests
    {
        private const string Jane = "cn=jane,ou=users,o=org";

        private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        private static DirectoryChangeEvent Change(DirectoryChangeType type = DirectoryChangeType.Add, string dn = Jane) =>
            new("users", type, dn, null, DateTimeOffset.UtcNow, []) { DeliveryId = Guid.NewGuid() };

        [Theory]
        [InlineData(DirectoryChangeType.Add, "OnAdd")]
        [InlineData(DirectoryChangeType.Modify, "OnModify")]
        [InlineData(DirectoryChangeType.Delete, "OnDelete")]
        [InlineData(DirectoryChangeType.ModDn, "OnModDn")]
        [InlineData(DirectoryChangeType.PasswordChange, "OnPasswordChange")]
        [InlineData(DirectoryChangeType.Other, "OnOther")]
        [InlineData((DirectoryChangeType)99, "OnOther")]
        public async Task Each_change_type_calls_its_own_method(DirectoryChangeType type, string method)
        {
            ScriptedBaseHandler handler = ScriptedBaseHandler.Runs(static _ => { });

            _ = await handler.HandleAsync(Change(type), Cancellation);

            Assert.Equal([method], handler.Called);
        }

        [Fact]
        public async Task A_handler_that_overrides_or_writes_nothing_returns_null()
        {
            foreach (DirectoryChangeType type in Enum.GetValues<DirectoryChangeType>())
            {
                Assert.Null(await new OverridesNothing().HandleAsync(Change(type), Cancellation));
                Assert.Null(await ScriptedBaseHandler.Runs(static _ => { }).HandleAsync(Change(type), Cancellation));
            }
        }

        [Fact]
        public async Task Records_come_back_in_the_order_of_the_calls()
        {
            DeleteEntry first = new("cn=b"), second = new("cn=a");

            HandlerResponse? response = await ScriptedBaseHandler.Runs(h =>
            {
                h.WriteBackRecord(first);
                h.WriteBackRecord(second);
            }).HandleAsync(Change(), Cancellation);

            Assert.Collection(response!.Records, r => Assert.Same(first, r), r => Assert.Same(second, r));
        }

        [Fact]
        public async Task An_exception_of_the_event_method_reaches_the_service()
        {
            TransientHandlerException busy = new("busy");
            ScriptedBaseHandler handler = ScriptedBaseHandler.Runs(h =>
            {
                h.WriteBackRecord(new DeleteEntry(Jane));
                throw busy;
            });

            Assert.Same(busy, await Assert.ThrowsAsync<TransientHandlerException>(() => handler.HandleAsync(Change(), Cancellation)));
        }

        [Fact]
        public async Task Events_handled_at_once_keep_their_records_apart()
        {
            TaskCompletionSource bothWrote = new(TaskCreationOptions.RunContinuationsAsynchronously);
            int writing = 0;
            ScriptedBaseHandler handler = new(async (h, change, ct) =>
            {
                h.WriteBackRecord(new DeleteEntry(change.Dn));
                if (Interlocked.Increment(ref writing) == 2)
                {
                    bothWrote.SetResult();
                }
                await bothWrote.Task.WaitAsync(ct);
                h.WriteBackRecord(new DeleteEntry(change.Dn));
            });

            HandlerResponse?[] responses = await Task.WhenAll(
                handler.HandleAsync(Change(dn: "cn=a"), Cancellation), handler.HandleAsync(Change(dn: "cn=b"), Cancellation));

            Assert.Equal(["cn=a", "cn=a"], responses[0]!.Records.Select(static r => r.Dn));
            Assert.Equal(["cn=b", "cn=b"], responses[1]!.Records.Select(static r => r.Dn));
        }

        [Fact]
        public async Task Tasks_an_event_method_awaits_can_write_in_parallel()
        {
            ScriptedBaseHandler handler = new(static (h, _, ct) =>
                Task.WhenAll(Enumerable.Range(0, 100).Select(i => Task.Run(() => h.WriteBackRecord(new DeleteEntry($"cn={i}")), ct))));

            HandlerResponse? response = await handler.HandleAsync(Change(), Cancellation);

            Assert.Equal(100, response!.Records.Select(static r => r.Dn).Distinct().Count());
        }

        [Fact]
        public void A_write_outside_an_event_is_refused()
        {
            ScriptedBaseHandler handler = ScriptedBaseHandler.Runs(static _ => { });

            _ = Assert.Throws<InvalidOperationException>(() => handler.WriteBackRecord(new DeleteEntry(Jane)));
        }

        [Fact]
        public async Task A_write_after_the_event_ended_is_refused()
        {
            TaskCompletionSource firstEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task? late = null;
            ScriptedBaseHandler handler = new(async (h, change, ct) =>
            {
                if (change.Dn == "cn=first")
                {
                    late = WriteLateAsync(h);
                    return;
                }
                firstEnded.SetResult(); // the first event's task writes while this event is under way
                _ = await Assert.ThrowsAsync<InvalidOperationException>(() => late!.WaitAsync(ct));
                h.WriteBackRecord(new DeleteEntry(change.Dn));
            });
            async Task WriteLateAsync(ScriptedBaseHandler h)
            {
                await firstEnded.Task;
                h.WriteBackRecord(new DeleteEntry("cn=late"));
            }

            Assert.Null(await handler.HandleAsync(Change(dn: "cn=first"), Cancellation));
            HandlerResponse? second = await handler.HandleAsync(Change(dn: "cn=second"), Cancellation);

            Assert.Equal("cn=second", Assert.Single(second!.Records).Dn);
        }

        [Fact]
        public async Task A_handler_called_by_another_keeps_its_own_records()
        {
            HandlerResponse? innerResponse = null;
            ScriptedBaseHandler inner = ScriptedBaseHandler.Runs(static h => h.WriteBackRecord(new DeleteEntry("cn=inner")));
            ScriptedBaseHandler outer = new(async (h, change, ct) =>
            {
                h.WriteBackRecord(new DeleteEntry("cn=1"));
                innerResponse = await inner.HandleAsync(change, ct);
                h.WriteBackRecord(new DeleteEntry("cn=2"));
            });

            HandlerResponse? outerResponse = await outer.HandleAsync(Change(), Cancellation);

            Assert.Equal(["cn=inner"], innerResponse!.Records.Select(static r => r.Dn));
            Assert.Equal(["cn=1", "cn=2"], outerResponse!.Records.Select(static r => r.Dn));
        }

        /// <summary>One call of each attribute function, for the given entry, and the modification it must give.</summary>
        private static readonly (string Name, Action<ScriptedBaseHandler, string> Call, ModificationKind Kind, byte[][] Values)[] AttributeCalls =
        [
            ("add text value", static (h, dn) => h.AddSourceAttributeValue("mail", "ä", dn), ModificationKind.Add, ["ä"u8.ToArray()]),
            ("add binary value", static (h, dn) => h.AddSourceAttributeValue("mail", [0, 255], dn), ModificationKind.Add, [[0, 255]]),
            ("set text value", static (h, dn) => h.SetSourceAttributeValue("mail", "ä", dn), ModificationKind.Replace, ["ä"u8.ToArray()]),
            ("set binary value", static (h, dn) => h.SetSourceAttributeValue("mail", [0, 255], dn), ModificationKind.Replace, [[0, 255]]),
            ("delete text value", static (h, dn) => h.DeleteSourceAttributeValue("mail", "ä", dn), ModificationKind.Delete, ["ä"u8.ToArray()]),
            ("delete binary value", static (h, dn) => h.DeleteSourceAttributeValue("mail", [0, 255], dn), ModificationKind.Delete, [[0, 255]]),
            ("add text values", static (h, dn) => h.AddSourceAttribute("mail", ["a", "b"], dn), ModificationKind.Add, ["a"u8.ToArray(), "b"u8.ToArray()]),
            ("add binary values", static (h, dn) => h.AddSourceAttribute("mail", new byte[][] { [1], [2] }, dn), ModificationKind.Add, [[1], [2]]),
            ("set text values", static (h, dn) => h.SetSourceAttribute("mail", ["a", "b"], dn), ModificationKind.Replace, ["a"u8.ToArray(), "b"u8.ToArray()]),
            ("set binary values", static (h, dn) => h.SetSourceAttribute("mail", new byte[][] { [1], [2] }, dn), ModificationKind.Replace, [[1], [2]]),
            ("set no values", static (h, dn) => h.SetSourceAttribute("mail", Array.Empty<string>(), dn), ModificationKind.Replace, []),
            ("delete attribute", static (h, dn) => h.DeleteSourceAttribute("mail", dn), ModificationKind.Replace, []),
        ];

        public static TheoryData<string> AttributeCallNames => [.. AttributeCalls.Select(static c => c.Name)];

        private static async Task<IReadOnlyList<ChangeRecord>> RecordsOf(Action<ScriptedBaseHandler> script, string dn = Jane)
        {
            HandlerResponse? response = await ScriptedBaseHandler.Runs(script).HandleAsync(Change(dn: dn), Cancellation);
            Assert.NotNull(response);
            return response.Records;
        }

        /// <summary>A record as text, such as <c>modify cn=a: Replace sn=x; Add mail=y,z</c>.</summary>
        private static string Show(ChangeRecord record) => $"{record.ChangeType} {record.Dn}" + record switch
        {
            ModifyEntry modify => ": " + string.Join("; ", modify.Modifications.Select(static m => $"{m.Kind} {m.Attribute}={Text(m.Values)}")),
            AddEntry add => ": " + string.Join("; ", add.Attributes.Select(static a => $"{a.Name}={Text(a.Values)}")),
            RenameEntry rename => $": {rename.NewRdn} under {rename.NewSuperior ?? "same"}, old RDN {(rename.DeleteOldRdn ? "deleted" : "kept")}",
            _ => "",
        };

        private static string Text(IEnumerable<byte[]> values) => string.Join(",", values.Select(System.Text.Encoding.UTF8.GetString));

        [Theory]
        [MemberData(nameof(AttributeCallNames))]
        public async Task Attribute_functions_give_the_modification_they_name(string name)
        {
            (_, Action<ScriptedBaseHandler, string> call, ModificationKind kind, byte[][] values) = AttributeCalls.Single(c => c.Name == name);

            foreach ((string dn, string expected) in new[] { (ScriptedBaseHandler.EventEntry, Jane), ("cn=staff,o=org", "cn=staff,o=org") })
            {
                ModifyEntry modify = Assert.IsType<ModifyEntry>(Assert.Single(await RecordsOf(h => call(h, dn))));

                Assert.Equal(expected, modify.Dn);
                AttributeModification modification = Assert.Single(modify.Modifications);
                Assert.Equal((kind, "mail"), (modification.Kind, modification.Attribute));
                Assert.Equal(values, modification.Values);
            }
        }

        [Fact]
        public async Task Consecutive_changes_to_one_entry_are_one_modify()
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.SetSourceAttributeValue("title", "Engineer");
                h.AddSourceAttributeValue("mail", "a");
                h.DeleteSourceAttribute("fax", Jane.ToUpperInvariant());
            });

            Assert.Equal([$"modify {Jane}: Replace title=Engineer; Add mail=a; Replace fax="], records.Select(Show));
        }

        [Fact]
        public async Task A_change_to_another_entry_starts_a_new_record()
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.SetSourceAttributeValue("title", "a");
                h.AddSourceAttributeValue("member", Jane, dn: "cn=staff,o=org");
                h.SetSourceAttributeValue("title", "b");
            });

            Assert.Equal([$"modify {Jane}: Replace title=a", $"modify cn=staff,o=org: Add member={Jane}", $"modify {Jane}: Replace title=b"], records.Select(Show));
        }

        [Fact]
        public async Task WriteBackRecord_is_not_grouped_with_the_calls_around_it()
        {
            ModifyEntry own = new(Jane, [AttributeModification.Replace("title", "own")]);

            IReadOnlyList<ChangeRecord> records = await RecordsOf(h =>
            {
                h.SetSourceAttributeValue("title", "a");
                h.WriteBackRecord(own);
                h.SetSourceAttributeValue("title", "b");
            });

            Assert.Equal([$"modify {Jane}: Replace title=a", $"modify {Jane}: Replace title=own", $"modify {Jane}: Replace title=b"], records.Select(Show));
            Assert.Same(own, records[1]);
        }

        [Fact]
        public async Task A_refused_call_leaves_the_other_changes_alone()
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.SetSourceAttributeValue("title", "a");
                _ = Assert.ThrowsAny<ArgumentException>(() => h.SetSourceAttributeValue("a:b", "x"));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.SetSourceAttributeValue("title", "x", dn: " "));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.AddSourceAttribute("title", Array.Empty<string>()));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.AddSourceAttribute("title", ["x", null!]));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.SetSourceAttribute("title", (IEnumerable<string>)null!));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.SetSourceAttribute("title", (IEnumerable<byte[]>)null!));
                h.SetSourceAttributeValue("sn", "b");
            });

            Assert.Equal([$"modify {Jane}: Replace title=a; Replace sn=b"], records.Select(Show));
        }

        [Fact]
        public async Task A_new_object_has_its_class_and_attributes()
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
                h.AddSourceObject("cn=new,o=org", "inetOrgPerson", new EntryAttribute("sn", "New"), new EntryAttribute("mail", "a", "b")));

            Assert.Equal(["add cn=new,o=org: objectClass=inetOrgPerson; sn=New; mail=a,b"], records.Select(Show));
        }

        [Fact]
        public async Task Attributes_added_straight_after_a_new_object_are_part_of_it()
        {
            const string dn = "cn=new,o=org";

            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.AddSourceObject(dn, "inetOrgPerson");
                h.SetSourceAttributeValue("sn", "New", dn);
                h.AddSourceAttributeValue("mail", "a", dn);
                h.AddSourceAttributeValue("mail", "b", dn);
                h.SetSourceAttributeValue("title", "own entry");
            });

            Assert.Equal([$"add {dn}: objectClass=inetOrgPerson; sn=New; mail=a; mail=b", $"modify {Jane}: Replace title=own entry"], records.Select(Show));
        }

        [Fact]
        public async Task Setting_an_attribute_of_a_new_object_again_replaces_it()
        {
            const string dn = "cn=new,o=org";

            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.AddSourceObject(dn, "inetOrgPerson");
                h.SetSourceAttributeValue("sn", "a", dn);
                h.SetSourceAttributeValue("SN", "b", dn);
            });

            Assert.Equal([$"add {dn}: objectClass=inetOrgPerson; sn=a", $"modify {dn}: Replace SN=b"], records.Select(Show));
        }

        [Fact]
        public async Task Deleting_from_a_new_object_starts_a_modify()
        {
            const string dn = "cn=new,o=org";

            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.AddSourceObject(dn, "inetOrgPerson", new EntryAttribute("mail", "a", "b"));
                h.DeleteSourceAttributeValue("mail", "a", dn);
                h.AddSourceAttributeValue("mail", "a", dn);
                h.DeleteSourceAttribute("title", dn);
            });

            Assert.Equal([$"add {dn}: objectClass=inetOrgPerson; mail=a,b", $"modify {dn}: Delete mail=a; Add mail=a; Replace title="], records.Select(Show));
        }

        [Fact]
        public async Task Delete_rename_and_move_give_their_records()
        {
            const string other = "cn=other,o=org";

            Assert.Equal([$"delete {Jane}"], (await RecordsOf(static h => h.DeleteSourceObject())).Select(Show));
            Assert.Equal([$"delete {other}"], (await RecordsOf(static h => h.DeleteSourceObject(other))).Select(Show));
            Assert.Equal([$"modrdn {Jane}: cn=jd under same, old RDN deleted"], (await RecordsOf(static h => h.RenameSourceObject("cn=jd"))).Select(Show));
            Assert.Equal([$"modrdn {other}: cn=jd under same, old RDN deleted"], (await RecordsOf(static h => h.RenameSourceObject("cn=jd", other))).Select(Show));
            Assert.Equal([$"modrdn {Jane}: cn=jane under ou=x,o=org, old RDN deleted"], (await RecordsOf(static h => h.MoveSourceObject("ou=x,o=org"))).Select(Show));
            Assert.Equal([$"modrdn {other}: cn=other under ou=x,o=org, old RDN deleted"], (await RecordsOf(static h => h.MoveSourceObject("ou=x,o=org", other))).Select(Show));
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
        public async Task After_a_rename_or_move_the_entry_has_its_new_DN(string dn, string? newRdn, string? newSuperior, string expected)
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(h =>
            {
                if (newRdn is not null)
                {
                    h.RenameSourceObject(newRdn);
                }
                if (newSuperior is not null)
                {
                    h.MoveSourceObject(newSuperior);
                }
                h.SetSourceAttributeValue("title", "x");
            }, dn);

            Assert.Equal($"modify {expected}: Replace title=x", Show(records[^1]));
        }

        [Fact]
        public async Task Renaming_another_entry_leaves_the_target_alone()
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                h.RenameSourceObject("cn=x", dn: "cn=other,o=org");
                h.SetSourceAttributeValue("title", "a");
                h.RenameSourceObject("cn=jd", dn: Jane);
                h.SetSourceAttributeValue("title", "b");
            });

            Assert.Equal($"modify {Jane}: Replace title=a", Show(records[1]));
            Assert.Equal("modify cn=jd,ou=users,o=org: Replace title=b", Show(records[3]));
        }

        [Fact]
        public async Task A_refused_rename_leaves_the_entry_where_it_was()
        {
            IReadOnlyList<ChangeRecord> records = await RecordsOf(static h =>
            {
                _ = Assert.ThrowsAny<ArgumentException>(() => h.RenameSourceObject("jd"));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.RenameSourceObject(null!));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.MoveSourceObject(null!));
                _ = Assert.ThrowsAny<ArgumentException>(() => h.MoveSourceObject(" "));
                h.SetSourceAttributeValue("title", "x");
            });

            Assert.Equal([$"modify {Jane}: Replace title=x"], records.Select(Show));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public async Task A_DN_that_is_missing_is_refused_and_not_taken_for_the_events_entry(string? missing)
        {
            Action<ScriptedBaseHandler>[] calls =
            [
                .. AttributeCalls.Select(c => (Action<ScriptedBaseHandler>)(h => c.Call(h, missing!))),
                h => h.AddSourceObject(missing!, "inetOrgPerson"),
                h => h.DeleteSourceObject(missing!),
                h => h.RenameSourceObject("cn=jd", missing!),
                h => h.MoveSourceObject("ou=x,o=org", missing!),
            ];

            HandlerResponse? response = await ScriptedBaseHandler.Runs(h =>
                Assert.All(calls, call => Assert.ThrowsAny<ArgumentException>(() => call(h)))).HandleAsync(Change(), Cancellation);

            Assert.Null(response);
        }

        private sealed class OverridesNothing : HandlerBase
        {
        }
    }
}