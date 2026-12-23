using System.Security.Cryptography;
using System.Text;
using Phonix.Api.Data;
using Xunit;

namespace Phonix.Api.Tests;

// The gateway's two signatures, which are deliberately NOT the same shape, and the clock window that keeps
// a captured confirmation from being replayed at us tomorrow.
public class ResidSignatureTests
{
    private const string Secret = "whsec_test_secret";

    private static string Hex(string payload, string key)
    {
        using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(mac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    [Fact]
    public void What_we_sign_on_the_way_out_is_the_body_then_the_timestamp()
    {
        var expected = Hex("{\"a\":1}1700000000", Secret);
        Assert.Equal(expected, ResidRules.SignRequest("{\"a\":1}", "1700000000", Secret));
    }

    [Fact]
    public void What_they_sign_on_the_way_in_is_the_timestamp_a_dot_then_the_body()
    {
        var expected = "sha256=" + Hex("1700000000.{\"a\":1}", Secret);
        Assert.Equal(expected, ResidRules.SignWebhook("{\"a\":1}", "1700000000", Secret));
    }

    [Fact]
    public void A_properly_signed_confirmation_is_accepted()
    {
        var now = DateTime.UtcNow;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var body = "{\"event\":\"payment_link.paid\"}";
        Assert.True(ResidRules.VerifyWebhook(body, ts, ResidRules.SignWebhook(body, ts, Secret), Secret, now));
    }

    [Fact]
    public void A_body_changed_after_signing_is_refused()
    {
        var now = DateTime.UtcNow;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var signature = ResidRules.SignWebhook("{\"total\":10000}", ts, Secret);
        Assert.False(ResidRules.VerifyWebhook("{\"total\":9000000}", ts, signature, Secret, now));
    }

    [Fact]
    public void Someone_elses_secret_is_refused()
    {
        var now = DateTime.UtcNow;
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var body = "{\"event\":\"payment_link.paid\"}";
        Assert.False(ResidRules.VerifyWebhook(body, ts, ResidRules.SignWebhook(body, ts, "another_secret"), Secret, now));
    }

    [Theory]
    [InlineData(400)]    // far enough in the past to be a replay
    [InlineData(-400)]   // or a clock we cannot trust
    public void A_confirmation_from_outside_the_clock_window_is_refused(int secondsOff)
    {
        var now = DateTime.UtcNow;
        var ts = DateTimeOffset.UtcNow.AddSeconds(-secondsOff).ToUnixTimeSeconds().ToString();
        var body = "{\"event\":\"payment_link.paid\"}";
        Assert.False(ResidRules.VerifyWebhook(body, ts, ResidRules.SignWebhook(body, ts, Secret), Secret, now));
    }

    [Fact]
    public void With_no_secret_configured_nothing_is_believed()
    {
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        Assert.False(ResidRules.VerifyWebhook("{}", ts, ResidRules.SignWebhook("{}", ts, ""), "", DateTime.UtcNow));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-number")]
    public void A_missing_or_nonsense_timestamp_is_refused(string? timestamp)
    {
        Assert.False(ResidRules.VerifyWebhook("{}", timestamp, "sha256=00", Secret, DateTime.UtcNow));
    }
}

public class ResidAmountAndUrlTests
{
    [Fact]
    public void The_shop_keeps_toman_and_the_gateway_is_told_rial()
    {
        Assert.Equal(1_500_000, ResidRules.TomanToRial(150_000));
        Assert.Equal(150_000, ResidRules.RialToToman(1_500_000));
    }

    [Theory]
    [InlineData("pay.example.ir", "https://pay.example.ir")]
    [InlineData("https://pay.example.ir/", "https://pay.example.ir")]
    [InlineData("http://localhost:3010", "http://localhost:3010")]
    [InlineData("javascript:alert(1)", "")]
    [InlineData("ftp://pay.example.ir", "")]
    [InlineData("", "")]
    public void A_base_url_is_either_http_or_nothing_at_all(string raw, string expected) =>
        Assert.Equal(expected, ResidRules.NormalizeBaseUrl(raw));

    [Theory]
    [InlineData(0, 900)]      // unset falls back to the gateway's own default
    [InlineData(10, 60)]      // below the gateway's floor
    [InlineData(99999, 3600)] // above its ceiling
    [InlineData(600, 600)]
    public void A_payment_window_is_brought_into_the_range_the_gateway_accepts(int given, int expected) =>
        Assert.Equal(expected, ResidRules.ClampTtl(given));
}
