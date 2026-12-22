using Beryllium.API;
using Beryllium.Ldap;
using Beryllium.Monitoring;

namespace Beryllium.Tests
{
    public sealed class DeleteTrackerTests
    {
        private const string Jane = "cn=jane,ou=users,o=x";
        private static readonly DateTimeOffset T0 = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        private readonly DeleteTracker _deletes = new();

        private bool Note(EdirEventType type, ClassifiedEvent change, double seconds = 0) =>
            this._deletes.IsRemovalAfterDelete((int)type, change, T0.AddSeconds(seconds));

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

            Assert.All(Enumerable.Range(1, 10), i => Assert.True(this.Note(EdirEventType.DeleteValue, Removed("member", $"cn=m{i},o=x"), i)));
        }

        [Fact]
        public void It_ends_after_a_few_seconds_counted_from_when_the_events_were_received()
        {
            this.Note(EdirEventType.DeleteEntry, Deleted());

            Assert.False(this.Note(EdirEventType.DeleteValue, Removed(), DeleteTracker.GoneFor.TotalSeconds));
            Assert.False(this.Note(EdirEventType.DeleteValue, Removed(), 0)); // forgotten, not just expired
        }
    }
}