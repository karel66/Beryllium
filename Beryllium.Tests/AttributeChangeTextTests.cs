using Beryllium.API;
using Beryllium.Logging;

namespace Beryllium.Tests
{
    public sealed class AttributeChangeTextTests
    {
        [Fact]
        public void Line_breaks_in_logged_values_are_escaped_so_a_value_cannot_start_a_log_line_of_its_own()
        {
            string details = AttributeChangeText.Describe(
            [
                new AttributeChange("description", AttributeChangeKind.Added, ["x\r\n2026-12-21 [INF] forged\u2028y\u2029z\u0085"], []),
                new AttributeChange("info", AttributeChangeKind.Removed, [], ["tab\there, back\\slash"]),
            ]);

            Assert.Equal(" description Added +[x\\r\\n2026-12-21 [INF] forged\\u2028y\\u2029z\\u0085]"
                + " info Removed -[tab\there, back\\\\slash]", details);
        }

        [Fact]
        public void Long_values_are_cut()
        {
            string longest = new('x', 200);

            Assert.Equal($" description Added +[{longest}, {longest}…]", AttributeChangeText.Describe(
                [new AttributeChange("description", AttributeChangeKind.Added, [longest, longest + "y"], [])]));
        }

        [Fact]
        public void An_attribute_removed_without_its_values_is_logged_as_all_values()
        {
            Assert.Equal(" mail Removed (all values)", AttributeChangeText.Describe([new AttributeChange("mail", AttributeChangeKind.Removed, [], [])]));
        }

        [Fact]
        public void No_changes_give_no_text() => Assert.Equal("", AttributeChangeText.Describe([]));
    }
}