using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Security;
using Phonix.Api.Services;

namespace Phonix.Api.Controllers;

// What the buyer's page is told once a link is reserved: where to go, and the figure the gateway is
// watching for, so the page can show it rather than send them off blind.
public sealed record ResidStartDto(int TransactionId, string Url, long TotalRial, long TotalToman,
    DateTime? ExpiresAtUtc, string? MaskedCard);

public sealed record ResidPaymentStatusDto(int TransactionId, string TxStatus, string? GatewayStatus,
    string? Url, long TotalRial, DateTime? ExpiresAtUtc);

// The automatic card-to-card gateway, from the shop's side.
//
// Two directions meet here. The buyer asks us to open a payment (authenticated, their own payment only),
// and the gateway tells us one was paid (unauthenticated, but signed). The second is the dangerous one:
// anybody can post JSON at a public URL, so nothing is believed before the signature, the clock and the
// payment's own state all agree — and even then the money is applied through DecideTransaction, the same
// single-winner path the panel and the receipt bot use, so a confirmation that arrives twice (the gateway
// retries at least once by design) credits exactly once.
[ApiController]
[Route("api/resid")]
public class ResidController : ControllerBase
{
    public const string Provider = "resid";

    // How many payment links one customer may have open at once. See Start for why there is a ceiling.
    private const int MaxLiveLinksPerCustomer = 3;

    private readonly IDataStore _store;
    private readonly IResidGateway _gateway;
    private readonly IUserMailer _mailer;
    private readonly ILogger<ResidController> _logger;

    public ResidController(IDataStore store, IResidGateway gateway, IUserMailer mailer, ILogger<ResidController> logger)
    {
        _store = store;
        _gateway = gateway;
        _mailer = mailer;
        _logger = logger;
    }

    private static string FrontendUrl => Environment.GetEnvironmentVariable("PHONIX_FRONTEND_URL") ?? "http://localhost:3000";

    // ── The buyer's side ────────────────────────────────────────────────────────────────────────────

    // Which payment method on the checkout page is the gateway, and what it may be used for. Public
    // because the checkout page has to know before anyone signs in; it carries no credential, only the
    // method id the shop already publishes.
    [AllowAnonymous]
    [HttpGet("method")]
    public object Method()
    {
        var s = _store.GetResidSettings();
        return s.Enabled
            ? new { methodId = s.PaymentMethodId, forOrders = s.ForOrders, forWallet = s.ForWallet, maxAutoAmount = s.MaxAutoAmount }
            : new { methodId = 0, forOrders = false, forWallet = false, maxAutoAmount = 0L };
    }


    // Opens (or re-opens) the payment page for one of the caller's own waiting payments. Called right after
    // checkout files the order, and again if they come back to a payment they left: an existing link that
    // is still live is handed back rather than reserving a second one, because two live links for one
    // payment is two different amounts the buyer could transfer, and only one of them would be matched.
    // The same thing by order code, which is all the checkout page has just after filing an order: it
    // finds that order's own waiting payment rather than making the page go looking for it.
    [Authorize]
    [HttpPost("start/order/{code}")]
    public async Task<ActionResult<ResidStartDto>> StartForOrder(string code)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        var tx = _store.GetUserTransactions(userId).FirstOrDefault(t =>
            string.Equals(t.OrderCode, code, StringComparison.OrdinalIgnoreCase)
            && t.Type == TxTypes.OrderPayment && t.Status == TxStatus.Pending);
        return tx is null ? NotFound() : await Start(tx.Id);
    }

    [Authorize]
    [HttpPost("start/{transactionId:int}")]
    public async Task<ActionResult<ResidStartDto>> Start(int transactionId)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        var settings = _store.GetResidSettings();
        if (!settings.Enabled) return BadRequest("درگاه پرداخت خودکار در حال حاضر فعال نیست.");

        var tx = _store.GetTransaction(transactionId);
        if (tx is null || tx.UserId != userId) return NotFound();
        if (tx.Status != TxStatus.Pending) return BadRequest("این پرداخت قبلاً تعیین تکلیف شده است.");
        if (tx.Type == TxTypes.OrderPayment && !settings.ForOrders) return BadRequest("پرداخت سفارش از این درگاه فعال نیست.");
        if (tx.Type == TxTypes.WalletTopUp && !settings.ForWallet) return BadRequest("شارژ کیف پول از این درگاه فعال نیست.");
        if (tx.Type != TxTypes.OrderPayment && tx.Type != TxTypes.WalletTopUp)
            return BadRequest("این نوع تراکنش از درگاه پرداخت پشتیبانی نمی‌شود.");

        var amount = Math.Abs(tx.Amount);
        if (amount <= 0) return BadRequest("مبلغ این پرداخت معتبر نیست.");
        if (settings.MaxAutoAmount > 0 && amount > settings.MaxAutoAmount)
            return BadRequest($"مبلغ این پرداخت از سقف درگاه خودکار ({settings.MaxAutoAmount:N0} تومان) بیشتر است.");

        // A link they already have, still payable: send them back to the same page and the same amount.
        if (tx.GatewayUrl is { Length: > 0 } existing && tx.GatewayStatus == "pending"
            && tx.GatewayExpiresAtUtc is DateTime until && until > DateTime.UtcNow.AddSeconds(30))
            return new ResidStartDto(tx.Id, existing, tx.GatewayAmountRial, ResidRules.RialToToman(tx.GatewayAmountRial), until, null);

        // Every link reserves a Rial figure nobody else may use until it expires, and the gateway has a
        // finite range of them: a customer filing payment after payment and opening a link for each could
        // exhaust it and stop the shop collecting from anyone. A handful of live links each is plenty for
        // anyone paying honestly — the rest wait until these expire or settle.
        var live = _store.GetUserTransactions(userId).Count(t =>
            t.Status == TxStatus.Pending && t.Id != tx.Id
            && t.GatewayProvider is not null && t.GatewayStatus == "pending"
            && t.GatewayExpiresAtUtc is DateTime e && e > DateTime.UtcNow);
        if (live >= MaxLiveLinksPerCustomer)
            return BadRequest("چند پرداخت باز دارید. یکی از آن‌ها را کامل کنید یا تا پایان مهلتش صبر کنید.");

        var link = await _gateway.CreateLinkAsync(amount, tx.Code, $"{FrontendUrl}/account/payment/return");
        if (link is null) return StatusCode(502, "ارتباط با درگاه پرداخت برقرار نشد. کمی بعد دوباره تلاش کنید یا رسید را دستی ثبت کنید.");

        var saved = _store.AttachGatewayLink(tx.Id, Provider, link);
        if (saved is null) return BadRequest("این پرداخت دیگر در انتظار نیست.");

        return new ResidStartDto(saved.Id, link.Url, link.TotalRial, ResidRules.RialToToman(link.TotalRial),
            link.ExpiresAtUtc, link.MaskedCard);
    }

    // What the buyer's page polls while they are away paying — and the safety net if a webhook is lost: it
    // asks the gateway itself, so a payment confirmed there is confirmed here even when nothing reached us.
    // The same, by the reference the gateway sends the buyer back with. Their own payment only.
    [Authorize]
    [HttpGet("status/code/{code}")]
    public async Task<ActionResult<ResidPaymentStatusDto>> StatusByCode(string code)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        var tx = _store.GetTransactionByCode(code);
        return tx is null || tx.UserId != userId ? NotFound() : await Status(tx.Id);
    }

    [Authorize]
    [HttpGet("status/{transactionId:int}")]
    public async Task<ActionResult<ResidPaymentStatusDto>> Status(int transactionId)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        var tx = _store.GetTransaction(transactionId);
        if (tx is null || tx.UserId != userId) return NotFound();

        if (tx.Status == TxStatus.Pending && tx.GatewayLinkId is { Length: > 0 } linkId)
        {
            var live = await _gateway.GetStatusAsync(linkId);
            if (live is not null) Apply(tx, live.Status, "پیگیری وضعیت درگاه");
        }

        var now = _store.GetTransaction(transactionId) ?? tx;
        return new ResidPaymentStatusDto(now.Id, now.Status.ToString(), now.GatewayStatus, now.GatewayUrl,
            now.GatewayAmountRial, now.GatewayExpiresAtUtc);
    }

    // ── The gateway's side ──────────────────────────────────────────────────────────────────────────

    // The signed message that says a customer paid. Public by necessity, so it proves itself: the shared
    // secret signs `${timestamp}.${body}`, the timestamp must be within five minutes of ours, and the body
    // is read raw — re-serializing it would change the bytes the signature was computed over.
    [AllowAnonymous]
    [HttpPost("webhook")]
    public async Task<IActionResult> Webhook()
    {
        var settings = _store.GetResidSettings();
        string raw;
        using (var reader = new StreamReader(Request.Body)) raw = await reader.ReadToEndAsync();

        if (!ResidRules.VerifyWebhook(raw, Request.Headers["X-Resid-Timestamp"], Request.Headers["X-Resid-Signature"],
                settings.WebhookSecret, DateTime.UtcNow))
        {
            _logger.LogWarning("Resid webhook refused: signature, clock or secret did not check out");
            return Unauthorized();
        }

        string? eventName;
        string? orderRef;
        string? status;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(raw);
            var root = doc.RootElement;
            eventName = root.TryGetProperty("event", out var e) ? e.GetString() : null;
            var data = root.TryGetProperty("data", out var d) ? d : default;
            orderRef = data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty("order_ref", out var o) ? o.GetString() : null;
            status = data.ValueKind == System.Text.Json.JsonValueKind.Object && data.TryGetProperty("status", out var s) ? s.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return BadRequest();
        }

        // A signed message we cannot place is answered 200 all the same: the gateway's own test event has no
        // payment behind it, and anything we refuse here it would retry for a day for no reason.
        if (string.IsNullOrWhiteSpace(orderRef)) return Ok(new { received = true });

        var tx = _store.GetTransactionByCode(orderRef);
        if (tx is null)
        {
            _logger.LogWarning("Resid webhook for unknown payment {OrderRef} ({Event})", orderRef, eventName);
            return Ok(new { received = true });
        }

        var state = status ?? eventName?.Split('.').LastOrDefault() ?? "";
        Apply(tx, state, "درگاه پرداخت خودکار");
        return Ok(new { received = true });
    }

    // ── Applying what the gateway says ──────────────────────────────────────────────────────────────

    // One place decides what a gateway state means for the shop's books, so the webhook and the polling
    // fallback can never disagree.
    //
    // paid is the only state that moves money, and it moves it through DecideTransaction: that refuses
    // anything not still Pending, in the same write, so the webhook arriving twice — or arriving while an
    // operator is approving the same payment by hand — credits exactly once and the loser is told.
    private void Apply(Transaction tx, string state, string via)
    {
        var normalized = (state ?? "").Trim().ToLowerInvariant();
        _store.SetGatewayStatus(tx.Id, normalized.Length == 0 ? "unknown" : normalized);

        if (normalized != "paid" && normalized != "manual_confirmed") return;

        var decision = _store.DecideTransaction(tx.Id, TxStatus.Approved, via, null, "درگاه رسید");
        if (!decision.Applied)
        {
            _logger.LogInformation("Resid confirmation for {Code} arrived after it was already decided", tx.Code);
            return;
        }

        _logger.LogInformation("Resid confirmed {Type} {Code} ({Amount:N0} toman)", tx.Type, tx.Code, Math.Abs(tx.Amount));

        // The in-site notification is written by the decision itself; the mail is not, and a payment that
        // settles while the buyer is in their banking app is exactly the moment they want telling.
        if (tx.Type == TxTypes.WalletTopUp || tx.Type == TxTypes.OrderPayment)
            _ = _mailer.TransactionDecidedAsync(_store.GetTransaction(tx.Id) ?? tx);
    }
}

// The gateway's credentials and switches. Owner-only: these keys collect money, and the webhook secret is
// the one thing proving a confirmation is real — nobody who merely holds the payments section needs them.
public sealed record ResidSettingsDto(bool Enabled, string BaseUrl, string ApiId, int PaymentMethodId,
    bool ForOrders, bool ForWallet, int TtlSeconds, long MaxAutoAmount,
    bool HasApiSecret, bool HasWebhookSecret, string WebhookUrl);

public sealed record ResidSettingsInput(bool Enabled, string? BaseUrl, string? ApiId, string? ApiSecret,
    string? WebhookSecret, int PaymentMethodId, bool ForOrders, bool ForWallet, int TtlSeconds, long MaxAutoAmount);

[ApiController]
[Route("api/resid-settings")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("payments")]
[OwnerOnly]
public class ResidSettingsController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly IResidGateway _gateway;

    public ResidSettingsController(IDataStore store, IResidGateway gateway)
    {
        _store = store;
        _gateway = gateway;
    }

    private static string ApiUrl => (Environment.GetEnvironmentVariable("PHONIX_API_URL") ?? "").TrimEnd('/');

    private static ResidSettingsDto ToDto(ResidSettings s) => new(
        s.Enabled, s.BaseUrl, s.ApiId, s.PaymentMethodId, s.ForOrders, s.ForWallet, s.TtlSeconds, s.MaxAutoAmount,
        HasApiSecret: !string.IsNullOrEmpty(s.ApiSecret),
        HasWebhookSecret: !string.IsNullOrEmpty(s.WebhookSecret),
        // The address to register in the gateway's own panel. Spelled out here so nobody has to guess it.
        WebhookUrl: (ApiUrl.Length > 0 ? ApiUrl : "https://<آدرس-سایت>/api") + "/resid/webhook");

    [HttpGet]
    public ResidSettingsDto Get() => ToDto(_store.GetResidSettings());

    [HttpPut]
    public ActionResult<ResidSettingsDto> Update(ResidSettingsInput input)
    {
        var baseUrl = ResidRules.NormalizeBaseUrl(input.BaseUrl);
        if (input.Enabled && baseUrl.Length == 0)
            return BadRequest("آدرس درگاه باید یک نشانی معتبر http یا https باشد.");

        _store.UpdateResidSettings(new ResidSettings
        {
            Enabled = input.Enabled,
            BaseUrl = baseUrl,
            ApiId = (input.ApiId ?? "").Trim(),
            ApiSecret = input.ApiSecret ?? "",
            WebhookSecret = input.WebhookSecret ?? "",
            PaymentMethodId = Math.Max(0, input.PaymentMethodId),
            ForOrders = input.ForOrders,
            ForWallet = input.ForWallet,
            TtlSeconds = input.TtlSeconds,
            MaxAutoAmount = Math.Max(0, input.MaxAutoAmount),
        });
        return ToDto(_store.GetResidSettings());
    }

    // Proves the saved settings actually reach the gateway, so a mistyped key is found here and not by a
    // customer at a checkout that does nothing.
    [HttpPost("check")]
    public async Task<ActionResult<object>> Check()
    {
        var error = await _gateway.CheckAsync();
        return Ok(new { ok = error is null, error });
    }
}
