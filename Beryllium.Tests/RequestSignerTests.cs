using System.Security.Cryptography;
using System.Text;

using Beryllium.API;
using Beryllium.Http;
using Beryllium.Options;

using Microsoft.Extensions.Time.Testing;

namespace Beryllium.Tests;

public class RequestSignerTests
{
    /// <summary>The key "12345678901234567890" (RFC 6238's test key) in base32.</summary>
    internal const string TestSeed = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    private static readonly byte[] RfcKey = Encoding.ASCII.GetBytes("12345678901234567890");

    private static readonly Guid DeliveryId = Guid.Parse("6F1C2B3A-4D5E-4F60-8A7B-9C0D1E2F3A4B");

    [Fact]
    public void Signs_timestamp_delivery_id_and_raw_body_with_hmac_sha256()
    {
        byte[] body = Encoding.UTF8.GetBytes("{\"dn\":\"cn=jürgen,o=org\"}");

        string signature = BerylliumSignature.Compute(RfcKey, 1111111109, DeliveryId, body);

        // What a receiver computes: HMAC-SHA256 over "{timestamp}.{deliveryId}.{rawBody}" as UTF-8, lowercase hex.
        string message = "1111111109.6f1c2b3a-4d5e-4f60-8a7b-9c0d1e2f3a4b." + Encoding.UTF8.GetString(body);
        string expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(RfcKey, Encoding.UTF8.GetBytes(message)));
        Assert.Equal(expected, signature);
        Assert.Matches("^sha256=[0-9a-f]{64}$", signature);
    }

    [Fact]
    public void Any_change_to_timestamp_id_or_body_changes_the_signature()
    {
        byte[] body = "{\"a\":1}"u8.ToArray();
        string signature = BerylliumSignature.Compute(RfcKey, 1000, DeliveryId, body);

        Assert.NotEqual(signature, BerylliumSignature.Compute(RfcKey, 1001, DeliveryId, body));
        Assert.NotEqual(signature, BerylliumSignature.Compute(RfcKey, 1000, Guid.NewGuid(), body));
        Assert.NotEqual(signature, BerylliumSignature.Compute(RfcKey, 1000, DeliveryId, "{\"a\":2}"u8.ToArray()));
        Assert.NotEqual(signature, BerylliumSignature.Compute(Encoding.ASCII.GetBytes("another key 12345678"), 1000, DeliveryId, body));
    }

    [Fact]
    public void Signs_with_the_current_unix_time_in_seconds()
    {
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1111111109).AddMilliseconds(999));
        var signer = new RequestSigner(RfcKey, time);

        var (timestamp, signature) = signer.Sign(DeliveryId, "{}"u8);

        Assert.Equal("1111111109", timestamp);
        Assert.Equal(BerylliumSignature.Compute(RfcKey, 1111111109, DeliveryId, "{}"u8), signature);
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
        Assert.Equal(RfcKey, RequestSigner.DecodeSeed(TestSeed));
        Assert.Equal(RfcKey, RequestSigner.DecodeSeed($" {TestSeed} "));
        Assert.Equal(RfcKey, RequestSigner.DecodeSeed(ProtectedPassword.Protect(TestSeed, [TestCertificates.Default])));
    }

    [Theory]
    [InlineData(null, "it is required")]
    [InlineData("  ", "it is required")]
    [InlineData("MZXW6YTBOI", "exactly 32 base32 characters")]
    [InlineData("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJ0", "exactly 32 base32 characters")]
    [InlineData("cms:bm90IGEgdmFsdWU=", "it cannot be decrypted")]
    public void A_bad_seed_is_rejected_without_showing_it(string? seed, string problem)
    {
        var message = RequestSigner.SeedProblem(seed);
        Assert.NotNull(message);
        Assert.Contains(problem, message);
        if (!string.IsNullOrWhiteSpace(seed))
        {
            Assert.DoesNotContain(seed, message);
        }
    }

    [Fact]
    public void A_protected_seed_that_is_not_a_seed_is_rejected()
    {
        var message = RequestSigner.SeedProblem(ProtectedPassword.Protect("not a seed", [TestCertificates.Default]));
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

    [Fact]
    public void A_receiver_turns_the_plain_seed_into_the_same_key()
    {
        Assert.Equal(RfcKey, BerylliumSignature.KeyFromSeed(TestSeed));
        Assert.Equal(RfcKey, BerylliumSignature.KeyFromSeed($" {TestSeed.ToLowerInvariant()} "));
        FormatException ex = Assert.Throws<FormatException>(() => BerylliumSignature.KeyFromSeed("MZXW6YTBOI"));
        Assert.DoesNotContain("MZXW6YTBOI", ex.Message);
    }

    [Fact]
    public void Verify_accepts_what_the_service_signs()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        byte[] body = "{\"a\":1}"u8.ToArray();
        (string timestamp, string signature) = new RequestSigner(RfcKey, new FakeTimeProvider(now)).Sign(DeliveryId, body);

        Assert.Equal(SignatureCheck.Ok, BerylliumSignature.Verify(RfcKey, timestamp, signature, DeliveryId, body, now, BerylliumSignature.DefaultTolerance));
        Assert.Equal(SignatureCheck.Ok, BerylliumSignature.Verify(RfcKey, timestamp, signature.ToUpperInvariant().Replace("SHA256=", "sha256="),
            DeliveryId, body, now.AddMinutes(5), BerylliumSignature.DefaultTolerance));
    }

    [Theory]
    [InlineData(null, "sha256=00", SignatureCheck.Missing)]
    [InlineData("1111111109", "", SignatureCheck.Missing)]
    [InlineData("11111x1109", "sha256=00", SignatureCheck.Malformed)]
    [InlineData("-1", "sha256=00", SignatureCheck.Malformed)]
    [InlineData("1111111109", "md5=00", SignatureCheck.Malformed)]
    [InlineData("1111111109", "sha256=00", SignatureCheck.Mismatch)]
    public void Verify_names_what_is_wrong_with_the_headers(string? timestamp, string signature, SignatureCheck expected)
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1111111109);

        Assert.Equal(expected, BerylliumSignature.Verify(RfcKey, timestamp, signature, DeliveryId, "{}"u8, now, BerylliumSignature.DefaultTolerance));
    }

    [Fact]
    public void Verify_refuses_a_changed_body_delivery_or_key_and_an_old_timestamp()
    {
        DateTimeOffset now = DateTimeOffset.FromUnixTimeSeconds(1111111109);
        byte[] body = "{\"a\":1}"u8.ToArray();
        (string timestamp, string signature) = BerylliumSignature.Sign(RfcKey, DeliveryId, body, now);
        TimeSpan tolerance = BerylliumSignature.DefaultTolerance;

        Assert.Equal(SignatureCheck.Mismatch, BerylliumSignature.Verify(RfcKey, timestamp, signature, DeliveryId, "{\"a\":2}"u8, now, tolerance));
        Assert.Equal(SignatureCheck.Mismatch, BerylliumSignature.Verify(RfcKey, timestamp, signature, Guid.NewGuid(), body, now, tolerance));
        Assert.Equal(SignatureCheck.Mismatch, BerylliumSignature.Verify(Encoding.ASCII.GetBytes("another key 12345678"), timestamp, signature,
            DeliveryId, body, now, tolerance));
        Assert.Equal(SignatureCheck.Mismatch, BerylliumSignature.Verify(RfcKey, "1111111110", signature, DeliveryId, body, now, tolerance));
        Assert.Equal(SignatureCheck.Skewed, BerylliumSignature.Verify(RfcKey, timestamp, signature, DeliveryId, body, now.AddSeconds(301), tolerance));
        Assert.Equal(SignatureCheck.Skewed, BerylliumSignature.Verify(RfcKey, timestamp, signature, DeliveryId, body, now.AddSeconds(-301), tolerance));
    }
}