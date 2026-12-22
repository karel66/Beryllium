using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;

namespace Beryllium.Tests
{
    public sealed class DeleteTrackerTests
    {
        private const string Jane = "cn=jane,ou=users,o=x";

        private readonly WatchedTimeProvider _time = new();
        private readonly DeleteTracker _deletes;

        public DeleteTrackerTests() => this._deletes = new DeleteTracker(this._time);

        private bool Note(EdirEventType type, ClassifiedEvent change) => this._deletes.IsRemovalAfterDelete((int)type, change);

        private static ClassifiedEvent Deleted(string dn = Jane) => new(DirectoryChangeType.Delete, dn, null, null);

        private static ClassifiedEvent Removed(string attribute = "mail", string? value = "jane@x", string dn = Jane) =>
            new(DirectoryChangeType.Modify, dn, null, new AttributeChange(attribute, AttributeChangeKind.Removed, [], value is null ? [] : [value]));

        private static ClassifiedEvent Added(string attribute) =>
            new(DirectoryChangeType.Modify, Jane, null, new AttributeChange(attribute, AttributeChangeKind.Added, ["x"], []));

        [Fact]
        public void Value_removals_right_after_a_delete_are_taken_as_gone_on_any_spelling_of_the_dn()
        {
            Assert.False(this.Note(EdirEventType.DeleteEntry, Deleted()));

            Assert.True(this.Note(EdirEventType.DeleteValue, Removed()));
            Assert.True(this.Note(EdirEventType.DeleteValue, Removed("cn", "jane", dn: "CN=Jane,OU=Users,O=X")));
            Assert.False(this.Note(EdirEventType.DeleteValue, Removed(dn: "cn=other,ou=users,o=x")));
        }

        [Fact]
        public void A_delete_attribute_is_never_taken_as_gone()
        {
            // eDirectory sends DeleteAttribute for a modify of a live entry (replace, remove all values), not after a delete.
            this.Note(EdirEventType.DeleteEntry, Deleted());

            Assert.False(this.Note(EdirEventType.DeleteAttribute, Removed(value: null)));
        }

        [Theory]
        [InlineData("create")]
        [InlineData("rename onto")]
        [InlineData("value added")]
        public void Anything_showing_the_entry_exists_again_ends_it(string how)
        {
            this.Note(EdirEventType.DeleteEntry, Deleted());

            _ = how switch
            {
                "create" => this.Note(EdirEventType.CreateEntry, new(DirectoryChangeType.Add, Jane, null, null)),
                "rename onto" => this.Note(EdirEventType.RenameEntry, new(DirectoryChangeType.ModDn, Jane, "cn=john,ou=users,o=x", null)),
                _ => this.Note(EdirEventType.AddValue, Added("cn")), // an attribute the filter may not watch
            };

            Assert.False(this.Note(EdirEventType.DeleteValue, Removed()));
        }

        [Fact]
        public void The_old_DN_of_a_move_is_gone_until_an_entry_is_created_there_and_the_new_DN_is_not()
        {
            const string moved = "cn=jane,ou=b,o=x";
            this.Note(EdirEventType.MoveSourceEntry, new(DirectoryChangeType.ModDn, moved, Jane, null));

            Assert.True(this.Note(EdirEventType.DeleteValue, Removed()));
            Assert.False(this.Note(EdirEventType.DeleteValue, Removed() with { Dn = moved }));

            this.Note(EdirEventType.CreateEntry, new(DirectoryChangeType.Add, Jane, null, null));
            Assert.False(this.Note(EdirEventType.DeleteValue, Removed()));
        }

        [Fact]
        public void Each_removal_extends_it_so_an_entry_with_very_many_values_is_covered_to_the_end()
        {
            this.Note(EdirEventType.DeleteEntry, Deleted());

            Assert.All(Enumerable.Range(1, 10), i =>
            {
                this._time.Advance(TimeSpan.FromSeconds(1));
                Assert.True(this.Note(EdirEventType.DeleteValue, Removed("member", $"cn=m{i},o=x")));
            });
        }

        [Fact]
        public void It_ends_after_a_few_seconds_counted_from_when_the_events_were_received()
        {
            this.Note(EdirEventType.DeleteEntry, Deleted());

            this._time.ClockChange = TimeSpan.FromHours(1); // a change of the system clock does not count
            Assert.True(this.Note(EdirEventType.DeleteValue, Removed()));

            this._time.Advance(DeleteTracker.GoneFor);
            Assert.False(this.Note(EdirEventType.DeleteValue, Removed()));
            Assert.Equal(0, this._deletes.Count); // forgotten, not just expired
        }

        [Fact]
        public void Deleting_very_many_entries_at_once_does_not_go_through_all_of_them_for_each()
        {
            for (int i = 0; i < DeleteTracker.PruneAt * 8; i++)
            {
                this.Note(EdirEventType.DeleteEntry, Deleted($"cn=u{i},o=x"));
            }
            Assert.InRange(this._deletes.Prunes, 1, 3);
            Assert.True(this.Note(EdirEventType.DeleteValue, Removed(dn: "cn=u0,o=x")));

            this._time.Advance(DeleteTracker.GoneFor);
            for (int i = 0; i < DeleteTracker.PruneAt * 8; i++)
            {
                this.Note(EdirEventType.DeleteEntry, Deleted($"cn=v{i},o=x"));
            }
            Assert.Equal(DeleteTracker.PruneAt * 8, this._deletes.Count); // the first ones are gone
        }
    }
}