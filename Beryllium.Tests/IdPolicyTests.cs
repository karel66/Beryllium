using Beryllium.API;
using Beryllium.Handlers;

using Novell.Directory.Ldap;

namespace Beryllium.Tests
{
    /// <summary>The numbers of an ID policy: which one is next, how it is written, and which policies are refused.</summary>
    public sealed class IdPolicyTests
    {
        private static IdPolicy Policy(string? last = null, string? min = "100", string? max = "2000", string? prefix = null,
            string? fill = null, string? area = null, string? include = null)
        {
            LdapAttributeSet set = [];
            foreach ((string name, string? value) in new[]
            {
                (IdPolicy.LastIdAttribute, last), (IdPolicy.MinAttribute, min), (IdPolicy.MaxAttribute, max), (IdPolicy.PrefixAttribute, prefix),
                (IdPolicy.FillAttribute, fill), (IdPolicy.AreaAttribute, area), (IdPolicy.AreaIncludesAttribute, include),
            })
            {
                if (value is not null)
                {
                    set.Add(new LdapAttribute(name, value));
                }
            }
            return IdPolicy.Read("wfid", new LdapEntry("cn=wfid,ou=ids,o=org", set));
        }

        [Theory]
        [InlineData(null, 100L)] // none issued yet
        [InlineData("100", 101L)]
        [InlineData("0150", 151L)]
        [InlineData("50", 100L)] // the minimum was raised
        [InlineData("1999", 2000L)]
        [InlineData("2000", null)]
        [InlineData("5000", null)] // the maximum was lowered
        public void The_next_number_follows_the_last_one_within_the_range(string? last, long? next) => Assert.Equal(next, Policy(last).Next());

        [Theory]
        [InlineData("100", "101,102,110-120", null, 103L)]
        [InlineData("109", "110-120,121", null, 122L)]
        [InlineData("109", "115-130, 110-120", "FALSE", 131L)] // not sorted, overlapping
        [InlineData("1999", "2000", null, null)]
        [InlineData("100", "101-2000000000", null, null)] // not gone through number by number
        [InlineData(null, "300-310,200", "TRUE", 200L)]
        [InlineData("200", "300-310,200", "TRUE", 300L)]
        [InlineData("310", "300-310,200", "TRUE", null)]
        [InlineData("100", " ", "TRUE", 101L)] // a blank list restricts nothing
        [InlineData(null, "50-105", "TRUE", 100L)] // the list reaches outside the range
        [InlineData("1999", "1990-3000", "TRUE", 2000L)]
        [InlineData("2000", "1990-3000", "TRUE", null)]
        [InlineData(null, "50-60,3000-4000", "TRUE", null)]
        public void The_list_leaves_numbers_out_or_names_the_only_ones(string? last, string area, string? include, long? next) =>
            Assert.Equal(next, Policy(last, area: area, include: include).Next());

        [Fact]
        public void The_largest_number_is_that_of_a_32_bit_integer()
        {
            Assert.Equal(2147483647L, Policy("2147483646", max: "2147483647").Next());
            Assert.Null(Policy("2147483647", max: "2147483647").Next());
        }

        [Fact]
        public void The_number_is_filled_to_the_digits_of_the_maximum_and_follows_the_prefix()
        {
            Assert.Equal("WFID0101", Policy(prefix: "WFID", fill: "TRUE").Format(101));
            Assert.Equal("WFID101", Policy(prefix: "WFID", fill: "FALSE").Format(101));
            Assert.Equal("101", Policy().Format(101));
        }

        [Fact]
        public void The_last_id_is_kept_as_it_is_stored() => Assert.Equal("0150", Policy("0150").LastId);

        [Theory]
        [InlineData(null, null, "2000", null)]
        [InlineData(null, "100", null, null)]
        [InlineData(null, "abc", "2000", null)]
        [InlineData(null, "-1", "2000", null)]
        [InlineData(null, "3000", "2000", null)]
        [InlineData("x1", "100", "2000", null)]
        [InlineData("99999999999999999999", "100", "2000", null)]
        [InlineData("9223372036854775807", "100", "9223372036854775807", null)] // one more would wrap round to a negative number
        [InlineData(null, "100", "2147483648", null)]
        [InlineData("2147483648", "100", "2147483647", null)]
        [InlineData(null, "100", "2000", "10-20-30")]
        [InlineData(null, "100", "2000", "10-")]
        [InlineData(null, "100", "2000", "9-3")]
        [InlineData(null, "100", "2000", "a")]
        public void A_policy_with_unusable_values_is_refused_by_name(string? last, string? min, string? max, string? area) =>
            Assert.Contains("wfid", Assert.Throws<IdPolicyException>(() => Policy(last, min, max, area: area)).Message);
    }
}