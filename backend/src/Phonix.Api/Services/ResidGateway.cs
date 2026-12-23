using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Phonix.Api.Data;
using Phonix.Api.Models;

namespace Phonix.Api.Services;

// Everything the shop says TO the Resid gateway. The other direction (the gateway telling us a customer
// paid) arrives as a signed webhook and lives in ResidController.
public interface IResidGateway
{
    // Reserves a payable link for an exact Toman amount. `orderRef` is our transaction code, which is what
    // comes back on the webhook — it is how a confirmation finds the payment it belongs to.
    //
    // `idempotencyKey` decides what a repeat of this call means to the gateway: the same key hands back the
    // link already reserved instead of burning a second amount. It must therefore identify THIS attempt,
    // not the payment — keyed on the payment alone, a buyer coming back to a link that had expired would be
    // handed the dead one again, for as long as the gateway remembers the key, and could never pay at all.
    Task<ResidLink?> CreateLinkAsync(long amountToman, string orderRef, string? callbackUrl,
        string? idempotencyKey = null, CancellationToken ct = default);
    Task<ResidStatus?> GetStatusAsync(string linkId, CancellationToken ct = default);
    Task<bool> CancelAsync(string linkId, CancellationToken ct = default);
    // A configuration check for the panel: does this base URL + key pair actually answer us?
    Task<string?> CheckAsync(CancellationToken ct = default);
}

public sealed class ResidGateway : IResidGateway
{
    private readonly IDataStore _store;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<ResidGateway> _logger;

    public ResidGateway(IDataStore store, IHttpClientFactory http, ILogger<ResidGateway> logger)
    {
        _store = store;
        _http = http;
        _logger = logger;
    }

    public async Task<ResidLink?> CreateLinkAsync(long amountToman, string orderRef, string? callbackUrl,
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        var s = _store.GetResidSettings();
        if (!Ready(s)) return null;

        var body = new Dictionary<string, object?>
        {
            ["base_amount_rial"] = ResidRules.TomanToRial(amountToman),
            ["order_ref"] = orderRef,
            ["ttl_seconds"] = ResidRules.ClampTtl(s.TtlSeconds),
        };
        if (!string.IsNullOrWhiteSpace(callbackUrl)) body["callback_url"] = callbackUrl;

        // Two clicks on «ورود به درگاه» a moment apart send the same key and get one link back, rather than
        // two reserved amounts of which the buyer can only ever pay one. A later, deliberate re-open sends a
        // different key (see the caller) and is meant to reserve a fresh one.
        using var res = await SendAsync(s, HttpMethod.Post, "/v1/payment-links", body,
            idempotencyKey is { Length: > 0 } ? idempotencyKey : orderRef, ct);
        if (res is null) return null;

        var root = res.RootElement;
        var id = Str(root, "id");
        var url = Str(root, "url");
        if (id is null || url is null) return null;
        return new ResidLink(id, url, Num(root, "total_amount_rial"), Time(root, "expires_at"), Str(root, "card_number_masked"));
    }

    public async Task<ResidStatus?> GetStatusAsync(string linkId, CancellationToken ct = default)
    {
        var s = _store.GetResidSettings();
        if (!Ready(s) || string.IsNullOrWhiteSpace(linkId)) return null;
        using var res = await SendAsync(s, HttpMethod.Get, $"/v1/payment-links/{Uri.EscapeDataString(linkId)}/status", null, null, ct);
        if (res is null) return null;
        var root = res.RootElement;
        var status = Str(root, "status");
        if (status is null) return null;
        return new ResidStatus(Str(root, "id") ?? linkId, status, Num(root, "total_rial"), Time(root, "paid_at"), Str(root, "order_ref"));
    }

    public async Task<bool> CancelAsync(string linkId, CancellationToken ct = default)
    {
        var s = _store.GetResidSettings();
        if (!Ready(s) || string.IsNullOrWhiteSpace(linkId)) return false;
        using var res = await SendAsync(s, HttpMethod.Post, $"/v1/payment-links/{Uri.EscapeDataString(linkId)}/cancel", new Dictionary<string, object?>(), null, ct);
        return res is not null;
    }

    public async Task<string?> CheckAsync(CancellationToken ct = default)
    {
        var s = _store.GetResidSettings();
        if (ResidRules.NormalizeBaseUrl(s.BaseUrl).Length == 0) return "آدرس درگاه وارد نشده یا معتبر نیست.";
        if (string.IsNullOrWhiteSpace(s.ApiId) || string.IsNullOrWhiteSpace(s.ApiSecret)) return "شناسه یا کلید API درگاه وارد نشده است.";
        // Listing links is the cheapest authenticated call there is: it proves the URL, the key pair and
        // the clock all line up, and changes nothing.
        using var res = await SendAsync(s, HttpMethod.Get, "/v1/payment-links?limit=1", null, null, ct);
        return res is null ? "درگاه پاسخ نداد یا کلیدها را نپذیرفت." : null;
    }

    private static bool Ready(ResidSettings s) =>
        s.Enabled && ResidRules.NormalizeBaseUrl(s.BaseUrl).Length > 0 &&
        !string.IsNullOrWhiteSpace(s.ApiId) && !string.IsNullOrWhiteSpace(s.ApiSecret);

    private async Task<JsonDocument?> SendAsync(ResidSettings s, HttpMethod method, string path,
        Dictionary<string, object?>? body, string? idempotencyKey, CancellationToken ct)
    {
        var baseUrl = ResidRules.NormalizeBaseUrl(s.BaseUrl);
        if (baseUrl.Length == 0) return null;

        // The signature covers the body EXACTLY as it goes on the wire, so it is serialized once and that
        // same string is both signed and sent. Re-serializing would be a different byte sequence.
        var raw = body is null ? "" : JsonSerializer.Serialize(body);
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();

        using var req = new HttpRequestMessage(method, baseUrl + path);
        req.Headers.TryAddWithoutValidation("X-Api-Id", s.ApiId.Trim());
        req.Headers.TryAddWithoutValidation("X-Timestamp", timestamp);
        req.Headers.TryAddWithoutValidation("X-Nonce", Guid.NewGuid().ToString("N"));
        req.Headers.TryAddWithoutValidation("X-Signature", ResidRules.SignRequest(raw, timestamp, s.ApiSecret));
        if (idempotencyKey is { Length: > 0 }) req.Headers.TryAddWithoutValidation("X-Idempotency-Key", idempotencyKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body is not null) req.Content = new StringContent(raw, Encoding.UTF8, "application/json");

        try
        {
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);
            using var res = await client.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                // The body is the gateway's problem+json; it names the reason and is worth having in the
                // log, because every failure here is a customer standing at a checkout that did nothing.
                _logger.LogWarning("Resid {Method} {Path} failed: {Status} {Body}", method, path, (int)res.StatusCode,
                    text.Length > 400 ? text[..400] : text);
                return null;
            }
            return text.Length == 0 ? null : JsonDocument.Parse(text);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Resid {Method} {Path} threw", method, path);
            return null;
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static DateTime? Time(JsonElement e, string name) =>
        Str(e, name) is { Length: > 0 } s && DateTime.TryParse(s, null,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var t)
            ? t : null;
}
