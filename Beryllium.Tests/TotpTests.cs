using System.Text;
using Beryllium.Http;
using Beryllium.Options;
using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests;

public class TotpTests
{
    /// <summary>The RFC 6238 test key "12345678901234567890" in base32.</summary>
    internal const string TestSeed = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    [Theory]
    // RFC 6238 appendix B, SHA1 column. The RFC uses 30-second steps, so the counter is time / 30.
    [InlineData(59L, "94287082")]
    [InlineData(1111111109L, "07081804")]
    [InlineData(1111111111L, "14050471")]
    [InlineData(1234567890L, "89005924")]
    [InlineData(2000000000L, "69279037")]
    [InlineData(20000000000L, "65353130")]
    public void Matches_the_rfc_6238_test_vectors(long unixSeconds, string expected) =>
        Assert.Equal(expected, Totp.Compute(RfcKey, unixSeconds / 30));

    [Fact]
    public void Uses_one_second_steps()
    {
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1111111109));
        var totp = new Totp(RfcKey, time);

        var first = totp.Current();
        time.Advance(TimeSpan.FromMilliseconds(999));
        Assert.Equal(first, totp.Current());
        time.Advance(TimeSpan.FromMilliseconds(1));
        var second = totp.Current();

        Assert.Equal(Totp.Compute(RfcKey, 1111111109), first);
        Assert.Equal(Totp.Compute(RfcKey, 1111111110), second);
        Assert.NotEqual(first, second);
        Assert.Matches("^[0-9]{8}$", second);
    }

    [Theory]
    [InlineData(TestSeed, "12345678901234567890")]
    [InlineData("gezdgnbvgy3tqojqgezdgnbvgy3tqojq", "12345678901234567890")]
    [InlineData("MZXW6YTBOI", "foobar")]
    [InlineData("", "")]
    public void Base32_decodes(string text, string expected) =>
        Assert.Equal(expected, Encoding.ASCII.GetString(Base32.Decode(text)));

    [Theory]
    [InlineData("GEZDGNBVGY3TQOJ0")]  // 0 is not in the alphabet
    [InlineData("MZXW6YTBOI======")]  // padding
    [InlineData("MZXW 6YTB")]
    [InlineData("GEZDGNBVGY3TQOJı")]  // dotless i upper-cases to I
    [InlineData("GEZDGNBVGY3TQOJſ")]  // long s upper-cases to S
    public void Base32_rejects_other_characters(string text)
    {
        Assert.False(Base32.IsValid(text));
        Assert.Throws<FormatException>(() => Base32.Decode(text));
    }

    [Fact]
    public void A_seed_is_taken_plain_or_protected()
    {
        Assert.Equal(RfcKey, Totp.DecodeSeed(TestSeed));
        Assert.Equal(RfcKey, Totp.DecodeSeed($" {TestSeed} "));
        Assert.Equal(RfcKey, Totp.DecodeSeed(ProtectedPassword.Protect(TestSeed, [TestCertificates.Default])));
    }

    [Theory]
    [InlineData(null, "it is required")]
    [InlineData("  ", "it is required")]
    [InlineData("MZXW6YTBOI", "exactly 32 base32 characters")]
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJ0", "exactly 32 base32 characters")]
    [InlineData("cms:bm90IGEgdmFsdWU=", "it cannot be decrypted")]
    public void A_bad_seed_is_rejected_without_showing_it(string? seed, string problem)
    {
        var message = Totp.SeedProblem(seed);
        Assert.NotNull(message);
        Assert.Contains(problem, message);
        if (!string.IsNullOrWhiteSpace(seed))
            Assert.DoesNotContain(seed, message);
    }

    [Fact]
    public void A_protected_seed_that_is_not_a_seed_is_rejected()
    {
        var message = Totp.SeedProblem(ProtectedPassword.Protect("not a seed", [TestCertificates.Default]));
        Assert.Contains("exactly 32 base32 characters", message);
        Assert.DoesNotContain("not a seed", message);
    }

    [Fact]
    public void The_validator_requires_a_usable_seed()
    {
        var filter = new MonitoredSearch { Name = "users", BaseDn = "o=org", Url = "https://idm.example/users" };
        var options = new BerylliumOptions { Filters = [filter] };
        Assert.Contains("Beryllium:Rest:Seed: it is required", Assert.Single(new SettingsValidator().Validate(null, options).Failures!));

        options.Rest.Seed = TestSeed;
        Assert.True(new SettingsValidator().Validate(null, options).Succeeded);
    }
}
