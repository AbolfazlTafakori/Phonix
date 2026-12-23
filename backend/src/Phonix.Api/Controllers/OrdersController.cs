using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Phonix.Api.Data;
using Phonix.Api.Dtos;
using Phonix.Api.Models;
using Phonix.Api.Security;
using Phonix.Api.Services;

namespace Phonix.Api.Controllers;

public record CustomerInputDto(string Label, string Value);
// One account's worth of customer inputs at checkout. A line with quantity 2 sends two of these.
public record UnitInputDto(List<CustomerInputDto>? Inputs, string? Note);
// `RenewToken` turns the line into a renewal of a V2Ray config the buyer already holds: same account, same
// link, a fresh term. It is the config page's own token, and it is validated against the signed-in buyer
// before the order is placed (see ResolveRenewal).
public record OrderLineInput(int ProductId, int Quantity, int? PlanId, List<UnitInputDto>? Units = null, List<CustomerInputDto>? Inputs = null, string? Note = null, string? RenewToken = null);
// `PriceLockToken` is the signed quote the buyer was holding when they committed to paying (see IPriceLock).
// Absent on any flow that never quoted one; the catalogue's current price is then used, as before.
public record PlaceOrderInput(List<OrderLineInput> Items, string PaymentMethod, bool FromWallet, string? DiscountCode, int? PaymentMethodId, int? CardId, string? ReceiptUrl, string? TrackingNumber, string? PaymentDate, string? Description, string? PriceLockToken = null, bool Gateway = false);
// One basket line to quote, and what the quote says it costs per unit.
public record PriceLockLineInput(int ProductId, int? PlanId);
public record PriceLockInput(List<PriceLockLineInput> Items);
public record PriceLockLineDto(int ProductId, int? PlanId, long UnitPrice);
public record PriceLockDto(string Token, int ExpiresInSeconds, List<PriceLockLineDto> Lines);
public record DeliverInput(string Content, bool Email, string? EmailSubject, string? EmailBody);
public record RejectOrderInput(string? Reason);
public record DeliverUnitInput(string Content, bool Email, string? EmailSubject, string? EmailBody, bool Final);
public record CancelOrderInput(string? Reason);
public record RejectUnitInput(string? Reason);
// What cancelling ONE account of an order would pay back, so the panel can show the exact figure before the
// operator commits instead of re-deriving the split in the browser.
public record UnitRefundPreview(long Refund, bool CanReject, string? Reason);

[ApiController]
[Route("api/orders")]
[Authorize]
// A checkout body is a handful of cart lines plus their per-account inputs. The framework default is 30 MB,
// which let a signed-in customer post an arbitrarily large Items array and make the server build, validate
// and hold the whole thing in one write transaction. 512 KB is far past any real cart (see MaxOrderLines for
// the matching semantic cap) while bounding what one request can spend.
[RequestSizeLimit(512 * 1024)]
public class OrdersController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly IEmailSender _email;
    private readonly ITelegramReceiptService _receiptBot;
    private readonly ITelegramOrderService _orderBot;
    private readonly IStockFulfillmentService _stock;
    private readonly IUserMailer _mailer;
    private readonly IFileStorageService _files;
    private readonly IPriceLock _priceLock;
    private readonly IV2RayFulfillmentService? _v2ray;
    private readonly IWireGuardFulfillmentService? _wireguard;
    public OrdersController(IDataStore store, IEmailSender email, ITelegramReceiptService receiptBot,
        ITelegramOrderService orderBot, IStockFulfillmentService stock, IUserMailer mailer,
        IFileStorageService files, IPriceLock priceLock,
        IV2RayFulfillmentService? v2ray = null, IWireGuardFulfillmentService? wireguard = null)
    {
        _files = files;
        _priceLock = priceLock;
        _v2ray = v2ray;
        _wireguard = wireguard;
        _store = store;
        _email = email;
        _receiptBot = receiptBot;
        _orderBot = orderBot;
        _stock = stock;
        _mailer = mailer;
    }

    // Quotes the current price of the basket and signs it, for the buyer who is about to pay.
    //
    // Called the moment checkout commits to a payment — the point past which the displayed amount must not
    // move, because it is the amount the buyer is about to transfer. The response is what the page must
    // display from then on: if the rate moved since the page last refreshed, these are the real numbers and
    // the page says so rather than quietly charging something else. The order is then placed with this token
    // and filed at exactly these prices.
    [HttpPost("price-lock")]
    public ActionResult<PriceLockDto> LockPrices(PriceLockInput input)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        if (input.Items is not { Count: > 0 }) return BadRequest("سبد خرید خالی است.");
        if (input.Items.Count > MaxOrderLines) return BadRequest("تعداد اقلام سبد بیش از حد مجاز است.");

        var lines = new List<PriceLockLineDto>();
        foreach (var item in input.Items.DistinctBy(i => (i.ProductId, i.PlanId)))
        {
            var product = _store.GetProduct(item.ProductId);
            if (product is null) continue;
            long price;
            if (item.PlanId is int planId)
            {
                var plan = product.Plans.FirstOrDefault(x => x.Id == planId && x.IsActive);
                if (plan is null) continue; // gone or disabled: nothing to quote, placement reports it properly
                price = plan.FinalPrice;
            }
            else price = product.FinalPrice;
            if (price <= 0) continue;
            lines.Add(new PriceLockLineDto(product.Id, item.PlanId, price));
        }
        if (lines.Count == 0) return BadRequest("قیمتی برای اقلام سبد یافت نشد.");

        var token = _priceLock.Issue(userId, lines.Select(l => (l.ProductId, l.PlanId, l.UnitPrice)));
        return new PriceLockDto(token, (int)PriceLock.Lifetime.TotalSeconds, lines);
    }

    // Announces an order's accounts to the orders group. The claim makes this safe to call from every approval
    // path: only the first one through actually posts.
    private void AnnounceToOrderBot(Order order)
    {
        // Preparing is the ordinary case: accounts still to hand over. Completed belongs here too, and it is
        // easy to miss why — when the pool serves every account the moment the money lands, the order is
        // finished before this line is reached, and a guard on Preparing alone would say nothing at all about
        // the sale that needed the least work. Those post as a plain «تحویل خودکار» notice with the order's
        // details and nothing to decide. Cancelled stays out: there is no sale to announce.
        if (order.Status is not (OrderStatus.Preparing or OrderStatus.Completed)) return;
        if (!_store.TryClaimOrderBotNotification(order.Id)) return;
        // Pass the stored order as-is: the bot decrypts the sensitive inputs itself when it builds the message.
        _ = _orderBot.NotifyOrderAsync(order);
    }

    private static string FrontendUrl => Environment.GetEnvironmentVariable("PHONIX_FRONTEND_URL") ?? "http://localhost:3000";

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-receipts", "orders-fulfillment", "orders-status")]
    [HttpGet]
    public IEnumerable<Order> Get([FromQuery] OrderStatus? status) => _store.GetOrders(status).Select(RevealInputs);

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-receipts", "orders-fulfillment", "orders-status")]
    [HttpGet("page")]
    public PagedResult<Order> GetPage([FromQuery] OrderStatus? status, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        // Paged in SQL, and only THIS page is decrypted: RevealInputs clones the order through the serializer
        // to unseal its sensitive fields, so running it over the whole table to display twenty rows made every
        // list view cost the shop's entire order history.
        (page, pageSize) = PagedResult<Order>.Clamp(page, pageSize);
        var (items, total) = _store.GetOrdersPage(status, page, pageSize);
        return new PagedResult<Order>(items.Select(RevealInputs).ToList(), total, page, pageSize);
    }

    // Every issued invoice is a completed order — the 16-digit number is minted exactly at that transition, so
    // an order that was never delivered simply has no invoice and never shows up here. `q` matches the invoice
    // number, the order code or the buyer's name. Customer inputs stay masked: an invoice never needs them.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("invoices")]
    [HttpGet("invoices")]
    public PagedResult<Order> Invoices([FromQuery] string? q, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var invoices = _store.GetOrders(OrderStatus.Completed)
            .Where(o => !string.IsNullOrWhiteSpace(o.InvoiceNumber));

        var term = (q ?? "").Trim();
        if (term.Length > 0)
        {
            // Staff type the number however their keyboard is set, so "۱۲۳" has to match "123".
            var digits = InputValidation.DigitsOnly(term);
            invoices = invoices.Where(o =>
                (digits.Length > 0 && (o.InvoiceNumber ?? "").Contains(digits, StringComparison.Ordinal))
                || o.Code.Contains(term, StringComparison.OrdinalIgnoreCase)
                || o.UserName.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        return PagedResult<Order>.From(invoices.ToList(), page, pageSize);
    }

    [HttpGet("user/{userId:int}")]
    public ActionResult<IEnumerable<Order>> ForUser(int userId)
    {
        if (!this.OwnsOrStaff(userId)) return Forbid();
        var orders = _store.GetUserOrders(userId).Select(RevealInputs);
        if (this.IsStaff()) return Ok(orders);
        // The buyer's own read: a seat out of warranty must not carry its credentials in the payload, or
        // "you can no longer see this account" would mean nothing more than a hidden element on the page.
        var revoked = _store.GetUserSeatSubmissions(userId).Where(s => s.Revoked).ToList();
        return Ok(orders.Select(o => WithheldForRevokedSeats(o, revoked)).ToList());
    }

    [HttpGet("{id:int}")]
    public ActionResult<Order> Get(int id)
    {
        var order = _store.GetOrder(id);
        if (order is null) return NotFound();
        if (!this.OwnsOrStaff(order.UserId)) return Forbid();
        var revealed = RevealInputs(order);
        if (this.IsStaff()) return revealed;
        return WithheldForRevokedSeats(revealed,
            _store.GetUserSeatSubmissions(order.UserId).Where(s => s.Revoked).ToList());
    }

    // Strips the credentials of this order's revoked seats, keeping each seat's own block and label so the
    // buyer's panel can still show WHICH profile was closed — with the reason in place of the details.
    private static Order WithheldForRevokedSeats(Order order, IReadOnlyList<SeatSubmission> revoked)
    {
        var mine = revoked.Where(s => s.OrderId == order.Id).ToList();
        if (mine.Count == 0) return order;
        var clone = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(order))!;
        foreach (var unit in clone.Units)
        {
            var seats = mine.Where(s => s.UnitId == unit.Id).Select(s => s.SeatIndex).ToHashSet();
            if (seats.Count == 0) continue;
            unit.DeliveryContent = SeatContent.MaskRevoked(unit.DeliveryContent, seats);
        }
        // An order delivered before purchases were split into accounts keeps its content on the ORDER, and the
        // seat that closes it is unit 0 — withheld here, or that buyer would keep reading what the panel says
        // they may no longer see.
        if (mine.Any(s => s.UnitId == 0) && !string.IsNullOrWhiteSpace(clone.DeliveryContent))
            clone.DeliveryContent = SeatContent.MaskRevoked(clone.DeliveryContent,
                mine.Where(s => s.UnitId == 0).Select(s => s.SeatIndex).ToHashSet());
        return clone;
    }

    // The customer invoice: what was actually DELIVERED, priced from the order's own figures with the
    // cancelled units' shares taken out. Computed here rather than in the browser so the amounts a buyer is
    // billed can never drift from the money that moved.
    [HttpGet("{id:int}/invoice")]
    public ActionResult<InvoiceDto> Invoice(int id)
    {
        var order = _store.GetOrder(id);
        if (order is null) return NotFound();
        if (!this.OwnsOrStaff(order.UserId)) return Forbid();
        // An invoice exists only once the order has been delivered — that's also when its number is issued.
        if (order.Status != OrderStatus.Completed) return BadRequest("فاکتور پس از تکمیل سفارش صادر می‌شود.");
        return InvoiceBuilder.Build(order, _store.GetUser(order.UserId));
    }

    // Returns a deep clone of the order with any encrypted sensitive customer inputs decrypted for display.
    // Cloning keeps the live store entity untouched (decrypting in place would persist the plaintext back to
    // store.json on the next flush). Orders without sensitive inputs are returned as-is to avoid the copy.
    private static Order RevealInputs(Order order)
    {
        var hasSensitive = order.Units.Any(u => u.CustomerInputs.Any(v => v.Sensitive))
            || order.Items.Any(i => i.CustomerInputs.Any(v => v.Sensitive));
        if (!hasSensitive) return order;
        var clone = JsonSerializer.Deserialize<Order>(JsonSerializer.Serialize(order))!;
        foreach (var unit in clone.Units)
            foreach (var v in unit.CustomerInputs)
                if (v.Sensitive) v.Value = SensitiveField.Reveal(v.Value);
        foreach (var item in clone.Items)               // legacy orders captured inputs at the line level
            foreach (var v in item.CustomerInputs)
                if (v.Sensitive) v.Value = SensitiveField.Reveal(v.Value);
        return clone;
    }

    // A real cart is a few lines. Each one costs a product lookup, per-unit input validation (up to 100 units
    // apiece) and a slot in the single write transaction that places the order, so an unbounded list is work
    // an authenticated caller can force cheaply — and the byte-level RequestSizeLimit above doesn't express
    // the actual limit, which is semantic.
    private const int MaxOrderLines = 50;

    [HttpPost]
    public ActionResult<Order> Place(PlaceOrderInput input)
    {
        if (input.Items is null || input.Items.Count == 0)
            return BadRequest("سبد خرید خالی است.");
        if (input.Items.Count > MaxOrderLines)
            return BadRequest($"تعداد اقلام سبد خرید نمی‌تواند بیش از {MaxOrderLines} مورد باشد.");

        // the order is always placed for the authenticated user, never a client-supplied id.
        var userId = this.CurrentUserId();
        var user = userId is int uid ? _store.GetUser(uid) : null;
        if (user is null) return Unauthorized();
        if (!user.EmailVerified) return StatusCode(403, "برای ثبت سفارش ابتدا ایمیل خود را تأیید کنید.");

        // When a card-to-card payment date is supplied for the remainder, it must be a real date and not in
        // the future; the store enforces presence, here we enforce validity (the client cannot be trusted).
        if (!string.IsNullOrWhiteSpace(input.PaymentDate) && !JalaliDate.IsValidAndNotFuture(input.PaymentDate))
            return BadRequest("تاریخ پرداخت نامعتبر است یا از امروز جلوتر است.");

        // The remainder's receipt arrives as an id from /transactions/upload-receipt, and that id encodes its
        // uploader — so an order can only cite a receipt this buyer actually uploaded, not one they named.
        if (!string.IsNullOrWhiteSpace(input.ReceiptUrl) && _files.OwnerOf(input.ReceiptUrl.Trim()) != user.Id)
            return BadRequest("رسید بارگذاری‌شده معتبر نیست. دوباره بارگذاری کنید.");

        // Validate and capture any per-plan customer inputs (e.g. account email/password) before placing the
        // order. Required fields are enforced here so the client can't skip them; sensitive values are
        // encrypted before they ever reach the store.
        // Fold duplicate lines (same product AND same plan) into one before anything else looks at them. A
        // basket can carry the product twice — the API accepts it and a cart that fails to merge produces it —
        // and every downstream rule pairs a line with "the units of this product+plan". Two lines against one
        // shared pool of units made those pairings disagree: the per-account refund divided one line's
        // quantity by both lines' units, and the units all came out numbered "اکانت ۱".
        var mergedLines = new List<OrderLineInput>();
        foreach (var line in input.Items)
        {
            // A line that predates per-unit input groups carries a single Inputs/Note pair instead; lift it
            // into a group so merging never silently drops what the buyer typed.
            var groups = line.Units is { Count: > 0 }
                ? new List<UnitInputDto>(line.Units)
                : (line.Inputs is { Count: > 0 } || !string.IsNullOrWhiteSpace(line.Note)
                    ? new List<UnitInputDto> { new(line.Inputs, line.Note) }
                    : new List<UnitInputDto>());

            // A renewal is tied to one specific existing service, so it can never fold into another line —
            // not even the same product and plan bought fresh alongside it.
            var at = string.IsNullOrWhiteSpace(line.RenewToken)
                ? mergedLines.FindIndex(m => m.ProductId == line.ProductId && m.PlanId == line.PlanId
                    && string.IsNullOrWhiteSpace(m.RenewToken))
                : -1;
            if (at < 0)
            {
                mergedLines.Add(line with { Units = groups.Count > 0 ? groups : null });
                continue;
            }
            var target = mergedLines[at];
            var combined = new List<UnitInputDto>(target.Units ?? new List<UnitInputDto>());
            combined.AddRange(groups);
            mergedLines[at] = target with
            {
                Quantity = target.Quantity + line.Quantity,
                Units = combined.Count > 0 ? combined : null,
            };
        }

        var lineInfo = new List<OrderLineInfo>();
        foreach (var line in mergedLines)
        {
            var renewToken = ResolveRenewal(line, user.Id, out var renewError);
            if (renewError is not null) return BadRequest(renewError);
            var info = BuildLineInfo(line, out var error);
            if (error is not null) return BadRequest(error);
            lineInfo.Add(info with { RenewToken = renewToken });
        }

        // A quote this buyer was given minutes ago, if they are holding one. Invalid or expired resolves to
        // null and the catalogue price applies — the page re-quotes and shows the new amount before anyone
        // pays, which is the only safe way for the number to change.
        var locked = _priceLock.Resolve(input.PriceLockToken, user.Id);

        var resid = _store.GetResidSettings();
        var residForOrders = resid is { Enabled: true, ForOrders: true } && resid.PaymentMethodId > 0;

        var result = _store.PlaceOrder(
            user,
            mergedLines.Select(i => (i.ProductId, i.Quantity, i.PlanId)),
            input.PaymentMethod,
            input.FromWallet,
            input.DiscountCode,
            input.PaymentMethodId,
            new RemainderPayment(input.CardId, input.ReceiptUrl, input.TrackingNumber, input.PaymentDate, input.Description,
                // The gateway path files an order with no receipt behind it, so it is allowed ONLY for the
                // payment method the shop has actually tied to the gateway. Otherwise anyone could send this
                // flag with any method and place receipt-less orders at will, holding stock they never paid for.
                Gateway: input.Gateway && residForOrders && input.PaymentMethodId == resid.PaymentMethodId),
            customerCheckout: true,
            lineInfo: lineInfo,
            lockedPrices: locked);
        if (result.Error is not null) return BadRequest(result.Error);

        var order = result.Order!;
        // Wallet covered everything → the order is already Preparing; pool-enabled products deliver now.
        _stock.AutoDeliverOrder(order);
        order = _store.GetOrder(order.Id) ?? order; // pick up whatever the pool just delivered
        // A fully wallet-paid order skips receipt approval, so this is the only place its remaining accounts
        // reach the orders group. (No-op for a card-to-card order: it's still PendingApproval and gets
        // announced when its receipt is approved.) The claim keeps a later approval from double-posting.
        AnnounceToOrderBot(order);
        // Card-to-card remainder → push its receipt to the admin Telegram chat for one-tap approve/reject
        // (no-op unless the receipt bot is enabled). Fire-and-forget: checkout never waits on Telegram.
        var payTx = _store.GetUserTransactions(order.UserId)
            .FirstOrDefault(t => t.OrderCode == order.Code && t.Type == TxTypes.OrderPayment && t.Status == TxStatus.Pending);
        // NOT for a gateway payment. There is no receipt to look at — the buyer has not transferred anything
        // yet — and posting it would put «تأیید / رد» buttons in the admin chat against a payment nobody has
        // made. One tap would deliver the order for free. The gateway's own confirmation files it instead.
        if (payTx is not null && payTx.GatewayProvider is null)
            _ = _receiptBot.NotifyDepositAsync(payTx, CancellationToken.None);

        // The customer's own copy of the order. Fire-and-forget for the same reason: checkout must not fail
        // because SMTP is slow or down.
        _ = _mailer.OrderPlacedAsync(order);

        return RevealInputs(order);
    }

    // Checks a line that claims to renew an existing V2Ray config and returns the token to carry onto the
    // unit, or null when the line is an ordinary purchase. Everything here is a rule the browser must not be
    // trusted with:
    //
    //   * the config link is deliberately shareable, so holding the token proves nothing about who is paying;
    //     only the account that BOUGHT the service may spend money renewing it;
    //   * a renewal is one service, so the quantity is pinned to one — two of them would take two payments
    //     and extend the same account once;
    //   * the plan has to be one this service could actually be moved onto: the same catalogue category AND
    //     the same server, because renewing writes the new term onto the client where it already lives.
    private string? ResolveRenewal(OrderLineInput line, int buyerId, out string? error)
    {
        error = null;
        var token = (line.RenewToken ?? "").Trim();
        if (token.Length == 0) return null;

        if (line.Quantity != 1)
        {
            error = "برای تمدید، تعداد باید یک باشد.";
            return null;
        }

        // The token names either a V2Ray or a WireGuard service; both share one token shape, so at most one
        // lookup answers.
        if (_store.FindUnitByV2RayToken(token) is not var (order, unit) || unit.V2Ray is not { Uuid.Length: > 0 } account)
            return ResolveWireGuardRenewal(line, buyerId, token, out error);
        if (order.UserId != buyerId)
        {
            // Same wording as "not found": telling a link holder that the service exists but belongs to
            // somebody else is more than they need to know.
            error = "سرویسی که قصد تمدید آن را دارید پیدا نشد.";
            return null;
        }
        if (account.PanelDeletedAtUtc is not null)
        {
            error = "این سرویس حذف شده است و دیگر قابل تمدید نیست؛ لطفاً سرویس جدید تهیه کنید.";
            return null;
        }
        if (unit.ProductId != line.ProductId)
        {
            error = "پلن انتخاب‌شده برای این سرویس نیست.";
            return null;
        }

        var product = _store.GetProduct(line.ProductId);
        if (product is null || product.V2RayCategoryId <= 0)
        {
            error = "این محصول قابل تمدید نیست.";
            return null;
        }
        // Any active category is a location this product offers, so the plan need not share the product's own
        // linked category — only the panel below still has to match, which is the rule that actually matters:
        // a renewal rewrites the term of the client where it already lives.
        if (line.PlanId is not int planId || _store.GetV2RayPlan(planId) is not { } plan
            || !plan.Active || plan.SoldOut)
        {
            error = "پلن انتخاب‌شده برای تمدید در دسترس نیست.";
            return null;
        }
        if (plan.PanelId != account.PanelId)
        {
            error = "برای تمدید، باید پلنی از همان سرور فعلی سرویس را انتخاب کنید.";
            return null;
        }

        return token;
    }

    // The WireGuard half of ResolveRenewal: the same rules against the W-UI catalogue and account record.
    private string? ResolveWireGuardRenewal(OrderLineInput line, int buyerId, string token, out string? error)
    {
        error = null;
        if (_store.FindUnitByWireGuardToken(token) is not var (order, unit) || unit.WireGuard is not { ClientId: > 0 } account)
        {
            error = "سرویسی که قصد تمدید آن را دارید پیدا نشد.";
            return null;
        }
        if (order.UserId != buyerId)
        {
            error = "سرویسی که قصد تمدید آن را دارید پیدا نشد.";
            return null;
        }
        if (account.PanelDeletedAtUtc is not null)
        {
            error = "این سرویس حذف شده است و دیگر قابل تمدید نیست؛ لطفاً سرویس جدید تهیه کنید.";
            return null;
        }
        if (unit.ProductId != line.ProductId)
        {
            error = "پلن انتخاب‌شده برای این سرویس نیست.";
            return null;
        }

        var product = _store.GetProduct(line.ProductId);
        if (product is null || product.V2RayCategoryId > 0 || product.WireGuardCategoryId <= 0)
        {
            error = "این محصول قابل تمدید نیست.";
            return null;
        }
        if (line.PlanId is not int planId || _store.GetWireGuardPlan(planId) is not { } plan
            || !plan.Active || plan.SoldOut)
        {
            error = "پلن انتخاب‌شده برای تمدید در دسترس نیست.";
            return null;
        }
        if (plan.PanelId != account.PanelId)
        {
            error = "برای تمدید، باید پلنی از همان سرور فعلی سرویس را انتخاب کنید.";
            return null;
        }

        return token;
    }

    private const int MaxInputLength = 1000;
    private const int MaxNoteLength = 2000;

    // Validates a checkout line's customer inputs against its plan and returns one entry per account the
    // customer is buying (quantity), with sensitive values encrypted. Lines whose plan collects nothing yield
    // null so the store still creates plain units. A required field missing on ANY account rejects the order.
    private OrderLineInfo BuildLineInfo(OrderLineInput line, out string? error)
    {
        error = null;
        if (line.PlanId is not int planId) return new OrderLineInfo(null);
        var plan = _store.GetProduct(line.ProductId)?.Plans.FirstOrDefault(p => p.Id == planId && p.IsActive);
        if (plan is null || !plan.CollectsInfo) return new OrderLineInfo(null);

        var qty = Math.Clamp(line.Quantity, 1, 100);
        // Per-unit groups; fall back to the legacy single Inputs/Note when Units isn't supplied.
        var groups = line.Units is { Count: > 0 }
            ? line.Units
            : new List<UnitInputDto> { new(line.Inputs, line.Note) };

        var units = new List<OrderUnitInfo>();
        for (var u = 0; u < qty; u++)
        {
            var group = u < groups.Count ? groups[u] : null;
            var supplied = group?.Inputs ?? new();
            var values = new List<OrderInputValue>();
            foreach (var field in plan.InputFields)
            {
                var raw = supplied.FirstOrDefault(s => s.Label == field.Label)?.Value?.Trim() ?? "";
                if (raw.Length == 0)
                {
                    if (field.Required) { error = $"فیلد «{field.Label}» برای اکانت {u + 1} الزامی است."; return new OrderLineInfo(null); }
                    continue;
                }
                if (raw.Length > MaxInputLength) raw = raw[..MaxInputLength];
                values.Add(new OrderInputValue
                {
                    Label = field.Label,
                    Value = field.Sensitive ? SensitiveField.Protect(raw) : raw,
                    Sensitive = field.Sensitive,
                });
            }

            string? note = null;
            if (plan.AllowNotes && !string.IsNullOrWhiteSpace(group?.Note))
            {
                note = group!.Note!.Trim();
                if (note.Length > MaxNoteLength) note = note[..MaxNoteLength];
            }
            units.Add(new OrderUnitInfo(values, note));
        }
        return new OrderLineInfo(units);
    }

    // ── Receipt approval (financial team) ──
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-receipts")]
    [HttpPost("{id:int}/approve")]
    public ActionResult<Order> Approve(int id)
    {
        if (_store.GetOrder(id) is null) return NotFound();
        // Only while the order still waits for its payment decision — one made in the receipt bot stands.
        var approval = _store.ApproveOrderPayment(id, User.Identity?.Name);
        if (approval.Order is not { } o) return Conflict(approval.Error);
        if (approval.SettledPayment is { } payment) _ = _receiptBot.ShowTransactionDecisionAsync(payment);
        // Pool first, announce second: an account the pool just delivered must never reach the group with
        // approve/reject buttons on it.
        _stock.AutoDeliverOrder(o);
        // Panel-provisioned services build themselves, exactly as they do when the payment is approved from
        // the transactions page or the receipt bot. This path used to leave them to the background sweep
        // alone, so an approval from the orders page looked like it had done nothing for up to a minute.
        // Not awaited: never let a panel's network hop fail an approval.
        if (_v2ray is not null) _ = _v2ray.ProvisionOrderAsync(o);
        if (_wireguard is not null) _ = _wireguard.ProvisionOrderAsync(o);
        var fresh = _store.GetOrder(o.Id) ?? o;
        AnnounceToOrderBot(fresh);
        return RevealInputs(fresh);
    }

    // Rejects the deposit receipt: cancels the order (restoring stock) with the staff-supplied reason.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-receipts")]
    [HttpPost("{id:int}/reject")]
    public ActionResult<Order> Reject(int id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RejectOrderInput? input)
    {
        var reason = string.IsNullOrWhiteSpace(input?.Reason) ? "رد رسید توسط بخش مالی" : input!.Reason!.Trim();
        var before = _store.GetOrder(id);
        if (before is null) return NotFound();
        // Rejecting a receipt is only for one still waiting: a payment already approved (here or in the receipt
        // bot) is not undone from this page. No cancellation penalty — this is our decision, not the customer's.
        var result = _store.CancelOrder(id, User.Identity?.Name, reason, applyPenalty: false, onlyIfAwaitingPayment: true);
        if (result.Error is not null) return Conflict(result.Error);
        if (result.SettledPayment is { } payment) _ = _receiptBot.ShowTransactionDecisionAsync(payment);
        TellCustomerCancelled(before, result.Order!, reason);
        return RevealInputs(result.Order!);
    }

    // ── Fulfillment (technical team), per account/unit ──
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpPost("{id:int}/complete")]
    public ActionResult<Order> Complete(int id) =>
        _store.SetOrderStatus(id, OrderStatus.Completed, User.Identity?.Name, "تکمیل سفارش") is { } o ? RevealInputs(o) : NotFound();

    // Temporary save: keeps an account's in-progress delivery content without delivering it.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpPost("{id:int}/units/{unitId:int}/draft")]
    public ActionResult<Order> SaveUnitDraft(int id, int unitId, DeliverInput input)
    {
        var order = _store.SaveUnitDraft(id, unitId, (input.Content ?? "").Trim(), User.Identity?.Name);
        return order is null ? NotFound() : RevealInputs(order);
    }

    // Delivers a single account: stores its content (shown in the buyer's account), optionally emails the
    // buyer, and completes the whole order once the last account is delivered.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpPost("{id:int}/units/{unitId:int}/deliver")]
    public async Task<ActionResult<Order>> DeliverUnit(int id, int unitId, DeliverUnitInput input)
    {
        // Rejected — here or in the orders group — means refunded; it is never delivered as well. (Re-sending an
        // already delivered account stays allowed: that is how a wrong delivery gets corrected.)
        if (_store.GetOrder(id)?.Units.FirstOrDefault(u => u.Id == unitId) is { Rejected: true } rejected)
            return Conflict(DecisionVia.AlreadyDecided("اکانت", "رد", DecisionVia.DescribeUnit(rejected.HandledBy)));
        var (order, justCompleted) = _store.DeliverUnit(id, unitId, (input.Content ?? "").Trim(), User.Identity?.Name);
        if (order is null) return NotFound();
        _ = _orderBot.ShowUnitDecisionAsync(order, unitId);
        // if this unit's content was pulled from the stock pool, the reserved item/slots are now spent.
        _store.MarkStockItemDelivered(id, unitId);
        _store.MarkStockSlotsDelivered(id, unitId);

        if (input.Email)
        {
            var user = _store.GetUser(order.UserId);
            var subject = string.IsNullOrWhiteSpace(input.EmailSubject) ? $"سفارش {order.Code} آماده شد" : input.EmailSubject!;
            var accountUrl = $"{FrontendUrl}/account";
            var (text, html) = EmailTemplates.OrderDelivered(order.Code, accountUrl, input.EmailBody);
            if (user is not null) await _email.SendAsync(user.Email, subject, text, html);
        }

        return RevealInputs(order);
    }

    // Builds the panel service for ONE unit, now, and waits for the answer.
    //
    // Provisioning is otherwise fire-and-forget (an approval must never fail because a panel is slow), which
    // leaves an operator looking at an undelivered order with no way to push it along and no way to see why.
    // This is that button: it runs the same code the approval and the sweep run, and — because the operator
    // is standing there — it AWAITS the result and reports the panel's own words when it fails.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpPost("{id:int}/units/{unitId:int}/provision")]
    public async Task<ActionResult<Order>> ProvisionUnit(int id, int unitId, CancellationToken ct)
    {
        var order = _store.GetOrder(id);
        var unit = order?.Units.FirstOrDefault(u => u.Id == unitId);
        if (order is null || unit is null) return NotFound("سفارش یا اکانت آن پیدا نشد.");
        if (unit.Delivered) return BadRequest("این اکانت قبلاً تحویل شده است.");
        if (unit.Rejected) return BadRequest("این اکانت لغو شده است.");

        var ok = _v2ray is not null && _v2ray.Handles(unit)
            ? await _v2ray.ProvisionAsync(order, unit, ct)
            : _wireguard is not null && _wireguard.Handles(unit)
                ? await _wireguard.ProvisionAsync(order, unit, ct)
                : throw new InvalidOperationException("not a panel unit");

        var fresh = _store.GetOrder(id);
        if (ok) return RevealInputs(fresh ?? order);

        // The attempt recorded why on the unit; hand that straight to the operator rather than a generic
        // failure they would then have to go and look up in the logs.
        var after = fresh?.Units.FirstOrDefault(u => u.Id == unitId);
        var reason = after?.V2Ray?.LastError ?? after?.WireGuard?.LastError;
        return BadRequest(string.IsNullOrWhiteSpace(reason) ? "ساخت سرویس روی پنل ناموفق بود." : reason);
    }

    // What the buyer would get back if THIS account were cancelled now. Read-only, and computed by the same
    // OrderRules the cancellation itself uses, so the number shown in the confirmation is the number paid.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpGet("{id:int}/units/{unitId:int}/refund-preview")]
    public ActionResult<UnitRefundPreview> RefundPreview(int id, int unitId)
    {
        var order = _store.GetOrder(id);
        if (order is null) return NotFound();
        var unit = order.Units.FirstOrDefault(u => u.Id == unitId);
        if (unit is null) return NotFound();
        if (unit.Delivered) return Ok(new UnitRefundPreview(0, false, "این اکانت قبلاً تحویل شده است."));
        if (unit.Rejected) return Ok(new UnitRefundPreview(unit.RefundedAmount, false, "این اکانت قبلاً لغو شده است."));
        return Ok(new UnitRefundPreview(OrderRules.UnitRefundAmount(order, unit), true, null));
    }

    // Cancels ONE account of an order: the product could not be supplied, but the rest of the basket is
    // unaffected. The buyer is refunded exactly this account's share of what they paid — its price less its
    // slice of the discount, plus its slice of VAT and the gateway fee — and its stock/slots go back. The
    // whole order settles itself once nothing is left pending. Until now this only existed behind the
    // Telegram buttons, so an operator working in the panel had no way to do it.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpPost("{id:int}/units/{unitId:int}/reject")]
    public ActionResult<Order> RejectUnit(int id, int unitId, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] RejectUnitInput? input)
    {
        var reason = string.IsNullOrWhiteSpace(input?.Reason)
            ? "عدم امکان ارائه سرویس"
            : input!.Reason!.Trim();
        var (order, refunded, error) = _store.RejectUnit(id, unitId, reason, User.Identity?.Name);
        if (error is not null) return Conflict(error);
        _ = _mailer.OrderUnitRejectedAsync(order!, unitId, reason, refunded);
        _ = _orderBot.ShowUnitDecisionAsync(order!, unitId);
        return RevealInputs(order!);
    }

    // Legacy whole-order deliver (kept for older flows): stores the in-site content and optionally emails.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("orders", "orders-fulfillment")]
    [HttpPost("{id:int}/deliver")]
    public async Task<ActionResult<Order>> Deliver(int id, DeliverInput input)
    {
        var order = _store.DeliverOrder(id, (input.Content ?? "").Trim(), User.Identity?.Name);
        if (order is null) return NotFound();

        if (input.Email)
        {
            var user = _store.GetUser(order.UserId);
            var subject = string.IsNullOrWhiteSpace(input.EmailSubject) ? $"سفارش {order.Code} آماده شد" : input.EmailSubject!;
            var accountUrl = $"{FrontendUrl}/account";
            var (text, html) = EmailTemplates.OrderDelivered(order.Code, accountUrl, input.EmailBody);
            if (user is not null) await _email.SendAsync(user.Email, subject, text, html);
        }

        return RevealInputs(order);
    }

    [HttpPost("{id:int}/cancel")]
    public ActionResult<Order> Cancel(int id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CancelOrderInput? input)
    {
        var order = _store.GetOrder(id);
        if (order is null) return NotFound();
        if (!this.OwnsOrStaff(order.UserId)) return Forbid();
        if (!this.IsStaff() && order.Status != OrderStatus.PendingApproval)
            return BadRequest("سفارش در این وضعیت توسط کاربر قابل لغو نیست. لطفاً با پشتیبانی تماس بگیرید.");
        // a staff cancellation can carry an explicit reason; a customer self-cancel falls back to a default.
        var reason = string.IsNullOrWhiteSpace(input?.Reason)
            ? (this.IsStaff() ? "لغو توسط پشتیبانی" : "لغو توسط کاربر")
            : input!.Reason;
        var before = order;
        // A customer may only cancel while the payment is still undecided — checked again inside the write, so a
        // receipt approved in Telegram a moment ago can't be cancelled out from under the delivery. Staff
        // cancelling is our decision: no penalty for the customer.
        var staff = this.IsStaff();
        var result = _store.CancelOrder(id, User.Identity?.Name, reason, applyPenalty: !staff, onlyIfAwaitingPayment: !staff);
        if (result.Error is not null) return BadRequest(result.Error);
        // Its receipt, if it was still waiting in the receipts group, now shows the cancellation there.
        if (result.SettledPayment is { } payment) _ = _receiptBot.ShowTransactionDecisionAsync(payment);
        // A customer who cancelled their own order already knows why; staff cancelling it owes them the reason.
        if (this.IsStaff()) TellCustomerCancelled(before, result.Order!, reason!);
        return result.Order!;
    }

    // Removes the order from the books. Cancelling is what undoes a sale — it refunds, restocks and tells the
    // customer why; this is the cleanup afterwards, for a record that should not be there at all. It is the
    // owner's call alone, because it erases history (the sale, its units, its seat-info submissions) that
    // every other role can only ever add to. Whatever stock the order still holds is handed back first — see
    // DeleteOrder. An account provisioned on a V2Ray or WireGuard panel lives outside this database and is
    // NOT removed with the order; take it off the panel there if it should go.
    [OwnerOnly]
    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id)
    {
        if (_store.GetOrder(id) is null) return NotFound();
        return _store.DeleteOrder(id) ? NoContent() : NotFound();
    }

    // The customer hears why their order was turned down — in the bell and by email, the reason in full. Until
    // now it only went into the order's internal history, so the buyer saw "cancelled" and nothing else.
    private void TellCustomerCancelled(Order? before, Order cancelled, string reason)
    {
        // Money had been taken if the order was already paid, or part of it came out of the wallet.
        var refunded = before is not null && (before.Status == OrderStatus.Preparing || before.WalletPaid > 0);
        _store.AddNotification(cancelled.UserId, "سفارش شما لغو شد",
            $"سفارش {cancelled.Code} لغو شد.\nدلیل: {reason}", "/account/orders");
        _ = _mailer.OrderCancelledAsync(cancelled, reason, refunded);
    }
}
