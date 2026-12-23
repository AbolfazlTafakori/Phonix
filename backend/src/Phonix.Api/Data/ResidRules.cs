using System.Security.Cryptography;
using System.Text;

namespace Phonix.Api.Data;

// The arithmetic and the signatures of the Resid gateway, kept apart from the HTTP so both sides of the
// conversation can be tested without a network: what we sign when we ask for a payment link, and what we
// demand of the message that comes back saying a customer has paid. The second one is the one that matters
// — it is the only thing standing between "the bank confirmed it" and "somebody posted JSON at us".
public static class ResidRules
{
    // The shop keeps its books in Toman; the gateway (and Iranian banking) speaks Rial.
    public const int RialPerToman = 10;

    public static long TomanToRial(long toman) => toman * RialPerToman;
    public static long RialToToman(long rial) => rial / RialPerToman;

    // Our side of the handshake: HMAC-SHA256 over body+timestamp, hex, with the merchant API secret. The
    // gateway's own guard computes exactly this (`${rawBody}${timestamp}`), so the two must not drift.
    public static string SignRequest(string rawBody, string timestamp, string apiSecret) =>
        HexHmac(rawBody + timestamp, apiSecret);

    // Their side: HMAC-SHA256 over `${timestamp}.${rawBody}`, sent as "sha256=<hex>". Different order from
    // the request signature above, deliberately — that is how the gateway defines each direction.
    public static string SignWebhook(string rawBody, string timestamp, string webhookSecret) =>
        "sha256=" + HexHmac(timestamp + "." + rawBody, webhookSecret);

    // How far out of step with us the sender's clock may be before a message is refused. A replayed
    // message is worthless to an attacker only while this window is short.
    public static readonly TimeSpan MaxSkew = TimeSpan.FromSeconds(300);

    // Everything the webhook must satisfy before a single Rial is credited: a secret configured at all, a
    // timestamp that is a number and recent, and a signature that matches byte for byte in constant time.
    // Returns false for every failure rather than saying which — the caller answers 401 either way.
    public static bool VerifyWebhook(string rawBody, string? timestampHeader, string? signatureHeader,
        string webhookSecret, DateTime utcNow)
    {
        if (string.IsNullOrEmpty(webhookSecret)) return false;
        if (string.IsNullOrWhiteSpace(timestampHeader) || string.IsNullOrWhiteSpace(signatureHeader)) return false;
        if (!long.TryParse(timestampHeader.Trim(), out var seconds)) return false;

        var sent = DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        if ((utcNow - sent).Duration() > MaxSkew) return false;

        var expected = SignWebhook(rawBody, timestampHeader.Trim(), webhookSecret);
        var given = signatureHeader.Trim().ToLowerInvariant();
        // Equal length is required before the comparison, which is what makes the comparison constant-time.
        if (expected.Length != given.Length) return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(given));
    }

    // A base URL as a person types it into the panel — with or without a trailing slash, with or without a
    // scheme — reduced to something we can safely concatenate a path onto. Anything that isn't http(s)
    // comes back empty, which turns the gateway off rather than firing requests at a scheme we don't mean.
    public static string NormalizeBaseUrl(string? raw)
    {
        var value = (raw ?? "").Trim().TrimEnd('/');
        if (value.Length == 0) return "";
        if (!value.Contains("://", StringComparison.Ordinal)) value = "https://" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return "";
        return value;
    }

    // The gateway refuses anything outside its own window, so a setting saved before the shop knew that is
    // brought into range here rather than failing every payment with a validation error from the far side.
    public const int MinTtlSeconds = 60;
    public const int MaxTtlSeconds = 3600;
    public static int ClampTtl(int seconds) => Math.Clamp(seconds <= 0 ? 900 : seconds, MinTtlSeconds, MaxTtlSeconds);

    private static string HexHmac(string payload, string key)
    {
        using var mac = new HMACSHA256(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(mac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }
}
