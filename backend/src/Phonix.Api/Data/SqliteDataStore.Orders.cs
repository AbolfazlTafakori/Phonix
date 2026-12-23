using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Phonix.Api.Models;
using Phonix.Api.Security;

namespace Phonix.Api.Data;

// Orders: reads, atomic PlaceOrder, discounts, status transitions, fulfillment.
// Partial of SqliteDataStore -- split by domain the same way the JSON StoreData is (StoreOrders.cs etc.).
public sealed partial class SqliteDataStore
{
    // ── Orders (reads) ──────────────────────────────────────────────────────────────────────────────────

    public Order? GetOrder(int id)
    {
        using var conn = OpenConnection();
        var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id });
        return json is null ? null : Deserialize<Order>(json);
    }

    public IReadOnlyList<Order> GetOrders(OrderStatus? status = null)
    {
        using var conn = OpenConnection();
        var sql = "SELECT DataJson FROM Orders";
        if (status is not null) sql += " WHERE Status = @status";
        sql += " ORDER BY Id DESC;";
        return conn.Query<string>(sql, new { status = status is null ? 0 : (int)status.Value })
            .Select(j => Deserialize<Order>(j)!).ToList();
    }

    // One page of orders, paged in SQL. The list endpoints used to read the WHOLE table, deserialize every
    // row and then keep twenty — work that grows with the shop's lifetime on a screen that always shows the
    // same twenty. Status is indexed, so the filtered count and the page both stay cheap as orders pile up.
    public (IReadOnlyList<Order> Items, int Total) GetOrdersPage(OrderStatus? status, int page, int pageSize)
    {
        using var conn = OpenConnection();
        var where = status is null ? "" : " WHERE Status = @status";
        var args = new { status = status is null ? 0 : (int)status.Value, take = pageSize, skip = (page - 1) * pageSize };
        var total = conn.ExecuteScalar<int>($"SELECT COUNT(*) FROM Orders{where}", args);
        var items = conn.Query<string>(
                $"SELECT DataJson FROM Orders{where} ORDER BY Id DESC LIMIT @take OFFSET @skip", args)
            .Select(j => Deserialize<Order>(j)!).ToList();
        return (items, total);
    }

    public IReadOnlyList<Order> GetUserOrders(int userId)
    {
        using var conn = OpenConnection();
        return conn.Query<string>("SELECT DataJson FROM Orders WHERE UserId = @userId ORDER BY Id DESC", new { userId })
            .Select(j => Deserialize<Order>(j)!).ToList();
    }

    // ── PlaceOrder: the fully-atomic high-traffic write ─────────────────────────────────────────────────
    // EVERYTHING — re-reading live stock + wallet, the oversell guard, the wallet debit, the stock
    // decrement, discount consumption, the order row, and the payment transactions — happens inside ONE
    // BEGIN IMMEDIATE transaction. Because the write lock is held for the whole unit of work, two concurrent
    // buyers can NEVER both take the last unit or both spend the same wallet balance: the second is serialized
    // behind the first and re-reads the post-commit state. Any failure rolls the whole thing back — no
    // half-charged wallet, no phantom stock decrement. This is the per-operation replacement for `_gate`.
    public PlaceOrderResult PlaceOrder(AppUser user, IEnumerable<(int productId, int quantity, int? planId)> items,
        string paymentMethod, bool fromWallet, string? discountCode = null, int? paymentMethodId = null,
        RemainderPayment? payment = null, bool customerCheckout = false, IReadOnlyList<OrderLineInfo>? lineInfo = null,
        IReadOnlyDictionary<(int productId, int? planId), long>? lockedPrices = null, BotCheckout? bot = null)
    {
        var itemList = items.ToList();
        return WriteTx<PlaceOrderResult>((conn, tx) =>
        {
            // Re-read the buyer INSIDE the transaction so wallet/level reflect the latest committed state,
            // never the (possibly stale) object the caller passed in.
            var liveUserJson = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Id = @id", new { id = user.Id }, tx);
            if (liveUserJson is null) return new PlaceOrderResult(null, "کاربر یافت نشد.");
            var buyer = Deserialize<AppUser>(liveUserJson)!;

            var settings = ReadSingleton<PricingSettings>(conn, tx, PricingKey);
            var paymentSettings = ReadSingleton<PaymentSettings>(conn, tx, PaymentKey);

            // Load every referenced product once (live row, under the write lock) for validation + mutation.
            var products = new Dictionary<int, Product>();
            foreach (var pid in itemList.Where(i => i.quantity > 0).Select(i => i.productId).Distinct())
            {
                var pj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Products WHERE Id = @pid", new { pid }, tx);
                // A V2Ray-linked product stores no plans of its own; the row on its own therefore has an
                // empty plan list, and the chosen plan would never be found. Project the linked category's
                // plans in — exactly as every other read of a product does — so the plan the customer picked
                // resolves here too.
                if (pj is not null) products[pid] = ApplyPanelPlans(Deserialize<Product>(pj)!);
            }

            var lines = new List<OrderItem>();
            var units = new List<OrderUnit>();
            for (var idx = 0; idx < itemList.Count; idx++)
            {
                var (productId, quantity, planId) = itemList[idx];
                if (quantity <= 0) continue;
                if (!products.TryGetValue(productId, out var p)) continue;

                ProductPlan? plan = null;
                if (planId is int pid)
                {
                    // A capped V2Ray plan that filled up is carried through as inactive, so say so plainly
                    // rather than letting the generic "not found" below explain a checkout that was valid
                    // when the page was opened.
                    if (p.V2RayCategoryId > 0 && GetV2RayPlan(pid) is { SoldOut: true } full)
                        return new PlaceOrderResult(null, $"ظرفیت فروش «{full.Title}» تکمیل شده است.");
                    if (p.V2RayCategoryId <= 0 && p.WireGuardCategoryId > 0 && GetWireGuardPlan(pid) is { SoldOut: true } fullWg)
                        return new PlaceOrderResult(null, $"ظرفیت فروش «{fullWg.Title}» تکمیل شده است.");

                    // a referenced plan must exist and be active; otherwise reject the line rather than
                    // silently charging the base price.
                    plan = p.Plans.FirstOrDefault(x => x.Id == pid && x.IsActive);
                    if (plan is null) continue;
                }
                // A customer must pick a plan whenever the product offers one: the plan carries the real price
                // AND the "collect info from the customer" step, so a plan-less checkout would both charge the
                // bare base price and skip the account details the plan requires. Staff/internal placement is
                // unaffected — it may still order at the base price.
                else if ((customerCheckout || bot is not null) && p.Plans.Any(x => x.IsActive))
                    return new PlaceOrderResult(null, $"برای «{p.Name}» باید یک پلن انتخاب کنید.");

                // In the Telegram bot only what staff opened for it, and only a plan that asks the buyer for
                // nothing — there is no form there to collect account details or device information.
                if (bot is not null && (!p.TelegramGuestSale || p.RequiredLevel > 1 || plan is { CollectsInfo: true } or { CollectSeatInfo: true }))
                    return new PlaceOrderResult(null, $"«{p.Name}» در ربات قابل خرید نیست.");

                var qty = Math.Min(quantity, 100);
                var planLabel = plan is null ? null : $"{plan.Type} · {plan.Months} ماهه";
                // The catalogue price, unless this buyer holds a live quote for the line. USD-priced products
                // follow a moving rate and the card-to-card flow has the buyer transfer the money BEFORE the
                // order exists, so charging today's catalogue at this moment could file the order for more
                // than they were shown and actually paid. The quote is server-issued and signed (IPriceLock),
                // so this can only ever be a price this server itself quoted, to this buyer, minutes ago.
                var catalogue = plan?.FinalPrice ?? p.FinalPrice;
                var unitPrice = lockedPrices is not null
                    && lockedPrices.TryGetValue((p.Id, plan?.Id), out var quoted) && quoted > 0
                        ? quoted
                        : catalogue;
                lines.Add(new OrderItem
                {
                    ProductId = p.Id, Name = p.Name, Image = p.Image, Plan = planLabel,
                    PlanMonths = plan?.Months, PlanId = plan?.Id, UserCount = plan?.UserCount ?? 0,
                    UnitPrice = unitPrice, Quantity = qty,
                });

                // A slot-fulfilled product's quantity is USERS ON ONE SHARED ACCOUNT (consecutive slots), so
                // the whole line is a single deliverable no matter the quantity.
                var unitCount = p.SlotFulfillment ? 1 : qty;
                var info = lineInfo is not null && idx < lineInfo.Count ? lineInfo[idx] : null;
                var lineUnits = info?.Units;
                for (var u = 0; u < unitCount; u++)
                {
                    var ui = lineUnits is not null && u < lineUnits.Count ? lineUnits[u] : null;
                    units.Add(new OrderUnit
                    {
                        Id = units.Count + 1, ProductId = p.Id, Name = p.Name, Image = p.Image, Plan = planLabel,
                        PlanId = plan?.Id, UserCount = plan?.UserCount ?? 0,
                        UnitIndex = u + 1, CustomerInputs = ui?.Inputs ?? new(), CustomerNote = ui?.Note,
                        // A renewal is always exactly one account (the checkout refuses any other quantity),
                        // so the token belongs to the line's single unit.
                        V2RayRenewToken = p.V2RayCategoryId > 0 ? info?.RenewToken : null,
                        WireGuardRenewToken = p.V2RayCategoryId <= 0 && p.WireGuardCategoryId > 0 ? info?.RenewToken : null,
                    });
                }
            }

            if (lines.Count == 0) return new PlaceOrderResult(null, "محصولی برای ثبت یافت نشد.");

            // identity-level gate (products default to level 1; a level-0 user can never purchase). A product opened
            // for the Telegram bot is sold there to anyone — that is what opening it means; it was checked above.
            if (bot is null)
            {
                foreach (var group in lines.GroupBy(l => l.ProductId))
                {
                    var p = products[group.Key];
                    if (buyer.VerificationLevel < p.RequiredLevel)
                        return new PlaceOrderResult(null, $"سطح احراز هویت شما برای «{p.Name}» کافی نیست.");
                }
            }

            // oversell guard: check-and-decrement is inside the IMMEDIATE tx, so two buyers can't both win.
            foreach (var group in lines.GroupBy(l => l.ProductId))
            {
                var p = products[group.Key];
                // A V2Ray product is supplied by its panel, which provisions on demand — it has no finite
                // counter to check, and gating on one would stop sales until an operator topped up a number
                // that means nothing here.
                if (p.IsPanelProvisioned) continue;
                var needed = group.Sum(l => l.Quantity);
                if (p.Stock < needed) return new PlaceOrderResult(null, $"موجودی «{p.Name}» کافی نیست.");
            }

            // What a V2Ray plan limits instead is how many of IT may be sold (V2RayPlan.Quantity; 0 = no
            // limit). Checked and incremented in this same transaction, so the last place can't be taken twice.
            var v2rayDemand = lines
                .Where(l => products[l.ProductId].V2RayCategoryId > 0 && l.PlanId is int)
                .GroupBy(l => l.PlanId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));

            V2RaySettings? v2ray = null;
            if (v2rayDemand.Count > 0)
            {
                v2ray = ReadSingleton<V2RaySettings>(conn, tx, V2RayKey);
                foreach (var (planId, wanted) in v2rayDemand)
                {
                    var vp = v2ray.Plans.FirstOrDefault(x => x.Id == planId);
                    if (vp is null || vp.Quantity <= 0) continue;
                    if (vp.Sold + wanted > vp.Quantity)
                        return new PlaceOrderResult(null, $"ظرفیت فروش «{vp.Title}» تکمیل شده است.");
                }
            }

            // The WireGuard catalogue caps its plans the same way.
            var wgDemand = lines
                .Where(l => products[l.ProductId] is { V2RayCategoryId: <= 0, WireGuardCategoryId: > 0 } && l.PlanId is int)
                .GroupBy(l => l.PlanId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));

            WireGuardSettings? wireguard = null;
            if (wgDemand.Count > 0)
            {
                wireguard = ReadSingleton<WireGuardSettings>(conn, tx, WireGuardKey);
                foreach (var (planId, wanted) in wgDemand)
                {
                    var wp = wireguard.Plans.FirstOrDefault(x => x.Id == planId);
                    if (wp is null || wp.Quantity <= 0) continue;
                    if (wp.Sold + wanted > wp.Quantity)
                        return new PlaceOrderResult(null, $"ظرفیت فروش «{wp.Title}» تکمیل شده است.");
                }
            }

            var subtotal = lines.Sum(l => l.LineTotal);
            var discount = ResolveDiscountTx(conn, tx, discountCode,
                lines.Select(l => new DiscountLine(l.ProductId, l.LineTotal, l.PlanId)).ToList());
            if (discount.Error is not null) return new PlaceOrderResult(null, discount.Error);
            var goodsTotal = subtotal - discount.Amount;

            var vat = settings.VatPercent > 0
                ? (long)Math.Round(goodsTotal * (double)settings.VatPercent / 100.0, MidpointRounding.AwayFromZero)
                : 0;
            var payable = goodsTotal + vat;

            var walletUsed = fromWallet ? Math.Min(buyer.Wallet, payable) : 0;
            var remainder = payable - walletUsed;

            // customer card-to-card for the remainder: validated BEFORE any mutation (nothing is written if it fails).
            BankCard? sourceCard = null;
            if (customerCheckout && remainder > 0)
            {
                if (paymentMethodId is null)
                    return new PlaceOrderResult(null, "برای پرداخت مبلغ باقیمانده، یک روش پرداخت انتخاب کنید.");
                if (payment?.CardId is not int cardId)
                    return new PlaceOrderResult(null, "یک کارت بانکی ثبت‌شده را انتخاب کنید.");
                var cardJson = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Cards WHERE Id = @cardId", new { cardId }, tx);
                sourceCard = cardJson is null ? null : Deserialize<BankCard>(cardJson);
                if (sourceCard is null || sourceCard.UserId != buyer.Id || sourceCard.Status != BankCardStatus.Approved)
                    return new PlaceOrderResult(null, "کارت انتخاب‌شده معتبر یا تأییدشده نیست.");
                // Through the gateway the money has not moved yet, so there is nothing to prove: no tracking
                // number, no date, no receipt. The card still has to be theirs and approved — the gateway
                // confirms a transfer, it does not vouch for who owns the account it came from.
                if (!payment.Gateway)
                {
                    if (string.IsNullOrWhiteSpace(payment.TrackingNumber))
                        return new PlaceOrderResult(null, "شماره پیگیری واریز را وارد کنید.");
                    if (string.IsNullOrWhiteSpace(payment.PaymentDate))
                        return new PlaceOrderResult(null, "تاریخ پرداخت را وارد کنید.");
                    if (paymentSettings.RequireReceipt && string.IsNullOrWhiteSpace(payment.ReceiptUrl))
                        return new PlaceOrderResult(null, "رسید پرداخت مبلغ باقیمانده را بارگذاری کنید.");
                }
            }
            if (bot is not null && remainder > 0)
            {
                if (paymentMethodId is null) return new PlaceOrderResult(null, "روش پرداخت مشخص نیست.");
                if (string.IsNullOrWhiteSpace(bot.ReceiptId)) return new PlaceOrderResult(null, "عکس رسید پرداخت دریافت نشد.");
            }

            // gateway fee applies only to the amount paid through the method (its own FeePercent, else global).
            // destMethod is also the destination the buyer paid TO — captured onto the receipt transaction below.
            long fee = 0;
            PaymentMethod? destMethod = null;
            if (paymentMethodId is int methodId && remainder > 0)
            {
                var pmJson = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM PaymentMethods WHERE Id = @methodId", new { methodId }, tx);
                var pm = pmJson is null ? null : Deserialize<PaymentMethod>(pmJson);
                destMethod = pm;
                if (pm is not null)
                {
                    var feePercent = pm.FeePercent > 0 ? pm.FeePercent : settings.GatewayFeePercent;
                    if (feePercent > 0)
                        fee = (long)Math.Round(remainder * (double)feePercent / 100.0, MidpointRounding.AwayFromZero);
                }
            }

            var name = string.IsNullOrWhiteSpace(buyer.Name) ? buyer.Username : buyer.Name;
            var order = new Order
            {
                UserId = buyer.Id, UserName = name, PaymentMethod = paymentMethod, Items = lines, Units = units,
                Subtotal = subtotal, DiscountCode = discount.Code?.Code, DiscountAmount = discount.Amount,
                DiscountProductIds = discount.Code?.ProductIds is { Count: > 0 } only ? only.ToList() : new(),
                DiscountPlanPicks = discount.Code?.ProductIds is { Count: > 0 }
                    ? (discount.Code!.PlanPicks ?? new()).Select(p => new DiscountPlanPick { ProductId = p.ProductId, PlanId = p.PlanId }).ToList()
                    : new(),
                WalletPaid = walletUsed, VatAmount = vat, FeeAmount = fee, Total = goodsTotal + vat + fee,
                ReceiptUrl = remainder > 0 && !string.IsNullOrWhiteSpace(payment?.ReceiptUrl ?? bot?.ReceiptId)
                    ? (payment?.ReceiptUrl ?? bot!.ReceiptId).Trim() : null,
                Date = Today(),
                PlacedVia = bot is null ? null : "telegram-bot",
                PlacedAtUtc = DateTime.UtcNow,
                Status = remainder == 0 ? OrderStatus.Preparing : OrderStatus.PendingApproval,
            };

            // ── mutations (all committed together) ──
            if (discount.Code is not null) ConsumeDiscountTx(conn, tx, discount.Code);

            foreach (var line in lines)
            {
                var p = products[line.ProductId];
                // Nothing to spend for a panel-provisioned product (see the stock check above).
                if (!p.IsPanelProvisioned) p.Stock = Math.Max(0, p.Stock - line.Quantity);
            }
            foreach (var p in products.Values) UpsertProduct(conn, tx, p); // persist decremented stock

            if (v2ray is not null)
            {
                foreach (var (planId, wanted) in v2rayDemand)
                {
                    var vp = v2ray.Plans.FirstOrDefault(x => x.Id == planId);
                    if (vp is not null && vp.Quantity > 0) vp.Sold += wanted;
                }
                WriteSingleton(conn, tx, V2RayKey, v2ray);
            }
            if (wireguard is not null)
            {
                foreach (var (planId, wanted) in wgDemand)
                {
                    var wp = wireguard.Plans.FirstOrDefault(x => x.Id == planId);
                    if (wp is not null && wp.Quantity > 0) wp.Sold += wanted;
                }
                WriteSingleton(conn, tx, WireGuardKey, wireguard);
            }

            if (walletUsed > 0)
            {
                buyer.Wallet -= walletUsed;
                InsertTransaction(conn, tx, new Transaction
                {
                    UserId = buyer.Id, UserName = name, Type = TxTypes.Purchase, Amount = -walletUsed,
                    Status = TxStatus.Approved, Method = "کیف پول", ApprovedVia = "wallet", Date = Today(),
                });
            }

            // insert the order, then stamp the derived Code and rewrite the payload (one transaction → atomic).
            var orderId = conn.ExecuteScalar<long>(@"
INSERT INTO Orders (UserId, Status, Code, Date, DataJson) VALUES (@UserId, @Status, @Code, @Date, @DataJson);
SELECT last_insert_rowid();",
                new { order.UserId, Status = (int)order.Status, order.Code, order.Date, DataJson = Serialize(order) }, tx);
            order.Id = (int)orderId;
            order.Code = $"PX-{100000 + order.Id}";
            var orderJson = Serialize(order);
            conn.Execute("UPDATE Orders SET Code = @Code, DataJson = @DataJson WHERE Id = @Id",
                new { order.Code, DataJson = orderJson, order.Id }, tx);
            AppendOutbox(conn, tx, "Orders", order.Id, SyncOp.Upsert, orderJson);

            if (customerCheckout && remainder > 0 && sourceCard is not null)
            {
                InsertTransaction(conn, tx, new Transaction
                {
                    UserId = buyer.Id, UserName = name, Type = TxTypes.OrderPayment,
                    Amount = -(order.Total - order.WalletPaid), Status = TxStatus.Pending, Method = paymentMethod,
                    ReceiptUrl = string.IsNullOrWhiteSpace(payment!.ReceiptUrl) ? null : payment.ReceiptUrl.Trim(),
                    SourceCard = sourceCard.CardNumber, SourceHolder = sourceCard.HolderName,
                    DestinationCard = destMethod?.Value, DestinationHolder = destMethod?.Holder,
                    TrackingNumber = (payment.TrackingNumber ?? "").Trim(),
                    PaymentDate = (payment.PaymentDate ?? "").Trim(),
                    GatewayProvider = payment.Gateway ? "resid" : null,
                    Description = string.IsNullOrWhiteSpace(payment.Description) ? null : payment.Description.Trim(),
                    OrderCode = order.Code, Date = Today(),
                });
            }

            // A bot purchase's receipt, waiting for staff exactly like one sent from the site's checkout.
            if (bot is not null && remainder > 0)
            {
                InsertTransaction(conn, tx, new Transaction
                {
                    UserId = buyer.Id, UserName = name, Type = TxTypes.OrderPayment,
                    Amount = -(order.Total - order.WalletPaid), Status = TxStatus.Pending, Method = paymentMethod,
                    ReceiptUrl = bot.ReceiptId.Trim(),
                    SourceHolder = bot.PayerName,
                    DestinationCard = destMethod?.Value, DestinationHolder = destMethod?.Holder,
                    TrackingNumber = (bot.TrackingNumber ?? "").Trim(),
                    PaymentDate = Today(),
                    Description = "ثبت‌شده از ربات تلگرام",
                    OrderCode = order.Code, Date = Today(),
                });
            }

            // recompute and persist the buyer's order stats from the live Orders table (mirrors RefreshUserOrderStats).
            buyer.Orders = conn.ExecuteScalar<int>(
                "SELECT COUNT(1) FROM Orders WHERE UserId = @id AND Status <> @cancelled",
                new { id = buyer.Id, cancelled = (int)OrderStatus.Cancelled }, tx);
            buyer.TotalSpent = conn.ExecuteScalar<long?>(
                "SELECT SUM(json_extract(DataJson,'$.Total')) FROM Orders WHERE UserId = @id AND Status = @completed",
                new { id = buyer.Id, completed = (int)OrderStatus.Completed }, tx) ?? 0;
            UpsertUser(conn, tx, buyer);

            return new PlaceOrderResult(order, null);
        });
    }

    // ── Discount helpers (transaction-scoped) ───────────────────────────────────────────────────────────

    private static DiscountResult ResolveDiscountTx(SqliteConnection conn, SqliteTransaction? tx, string? code,
        IReadOnlyList<DiscountLine> lines)
    {
        if (string.IsNullOrWhiteSpace(code)) return new DiscountResult(null, 0, null);
        var json = conn.QueryFirstOrDefault<string>(
            "SELECT DataJson FROM DiscountCodes WHERE Code = @code COLLATE NOCASE LIMIT 1", new { code = code.Trim() }, tx);
        var dc = json is null ? null : Deserialize<DiscountCode>(json);
        return DiscountRules.Resolve(dc, lines, DateTime.UtcNow);
    }

    // The inverse of ConsumeDiscountTx, for an order that is being cancelled. Named by code because that is
    // all the order keeps; a code deleted or renamed since is simply nothing to give back. Never drops below
    // zero, so replaying a cancel can't manufacture extra capacity on a limited code.
    private void ReleaseDiscountTx(SqliteConnection conn, SqliteTransaction tx, string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return;
        var json = conn.QueryFirstOrDefault<string>(
            "SELECT DataJson FROM DiscountCodes WHERE Code = @code COLLATE NOCASE LIMIT 1",
            new { code = code.Trim() }, tx);
        if (json is null || Deserialize<DiscountCode>(json) is not { } dc || dc.UsedCount <= 0) return;

        dc.UsedCount--;
        var updated = Serialize(dc);
        conn.Execute("UPDATE DiscountCodes SET DataJson = @DataJson WHERE Id = @Id",
            new { DataJson = updated, dc.Id }, tx);
        AppendOutbox(conn, tx, "DiscountCodes", dc.Id, SyncOp.Upsert, updated);
    }

    private void ConsumeDiscountTx(SqliteConnection conn, SqliteTransaction tx, DiscountCode dc)
    {
        dc.UsedCount++;
        var json = Serialize(dc);
        conn.Execute("UPDATE DiscountCodes SET DataJson = @DataJson WHERE Id = @Id",
            new { DataJson = json, dc.Id }, tx);
        AppendOutbox(conn, tx, "DiscountCodes", dc.Id, SyncOp.Upsert, json);
    }

    // ── Discount codes (admin CRUD + public resolve) ────────────────────────────────────────────────────
    public IReadOnlyList<DiscountCode> GetDiscountCodes() =>
        AllJson<DiscountCode>("DiscountCodes").OrderByDescending(d => d.Id).ToList();

    public DiscountCode AddDiscountCode(DiscountCode code) =>
        WriteTx((conn, tx) =>
        {
            code.UsedCount = 0;
            var id = (int)conn.ExecuteScalar<long>(
                "INSERT INTO DiscountCodes (Code, DataJson) VALUES (@Code, @DataJson); SELECT last_insert_rowid();",
                new { code.Code, DataJson = Serialize(code) }, tx);
            code.Id = id;
            var json = Serialize(code);
            conn.Execute("UPDATE DiscountCodes SET Code = @Code, DataJson = @d WHERE Id = @id",
                new { code.Code, d = json, id }, tx);
            AppendOutbox(conn, tx, "DiscountCodes", id, SyncOp.Upsert, json);
            return code;
        });

    // Mirrors StoreData.UpdateDiscountCode: copies the editable fields onto the stored row, preserving UsedCount.
    public bool UpdateDiscountCode(DiscountCode code) =>
        WriteTx((conn, tx) =>
        {
            var ej = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM DiscountCodes WHERE Id = @Id", new { code.Id }, tx);
            if (ej is null) return false;
            var existing = Deserialize<DiscountCode>(ej)!;
            existing.Code = code.Code;
            existing.Type = code.Type;
            existing.Value = code.Value;
            existing.MinOrder = code.MinOrder;
            existing.MaxDiscount = code.MaxDiscount;
            existing.UsageLimit = code.UsageLimit;
            existing.IsActive = code.IsActive;
            existing.ExpiresAt = code.ExpiresAt;
            existing.ProductIds = code.ProductIds ?? new();
            existing.PlanPicks = code.PlanPicks ?? new();
            var json = Serialize(existing);
            conn.Execute("UPDATE DiscountCodes SET Code = @Code, DataJson = @d WHERE Id = @id",
                new { existing.Code, d = json, id = existing.Id }, tx);
            AppendOutbox(conn, tx, "DiscountCodes", existing.Id, SyncOp.Upsert, json);
            return true;
        });

    public bool DeleteDiscountCode(int id) => DeleteRow("DiscountCodes", id);

    // Validates a code against a subtotal WITHOUT consuming it (consumption happens atomically in PlaceOrder).
    // Reuses the transaction-scoped resolver on a plain read connection.
    public DiscountResult ResolveDiscount(string? code, IReadOnlyList<DiscountLine> lines)
    {
        if (string.IsNullOrWhiteSpace(code)) return new DiscountResult(null, 0, null);
        using var conn = OpenConnection();
        return ResolveDiscountTx(conn, null, code, lines);
    }

    // ── Order status transitions (atomic refunds + referral earnings) ───────────────────────────────────

    // Stamps the order's invoice number the first time it completes. Random rather than sequential so the
    // number doesn't leak the shop's order count, and re-checked against every existing invoice so it is
    // unique. Runs inside the caller's write transaction, so the number and the Completed status land together.
    private static void EnsureInvoiceNumber(SqliteConnection conn, SqliteTransaction tx, Order o)
    {
        if (!string.IsNullOrWhiteSpace(o.InvoiceNumber)) return; // already issued — never re-issue
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var candidate = NewInvoiceNumber();
            var taken = conn.QueryFirstOrDefault<long?>(
                "SELECT 1 FROM Orders WHERE json_extract(DataJson,'$.InvoiceNumber') = @candidate LIMIT 1",
                new { candidate }, tx);
            if (taken is null) { o.InvoiceNumber = candidate; return; }
        }
        // 16 collisions in a 10^16 space cannot happen by chance; failing loudly beats delivering an order
        // with no invoice number, which the panel's invoice section relies on.
        throw new InvalidOperationException("Could not allocate a unique invoice number.");
    }

    private static string NewInvoiceNumber()
    {
        Span<byte> bytes = stackalloc byte[8];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        var value = BitConverter.ToUInt64(bytes) % 10_000_000_000_000_000UL;
        return value.ToString("D16", CultureInfo.InvariantCulture);
    }

    // Removes an order outright. This is NOT the ordinary way out of a sale — cancelling is, and it refunds,
    // restocks and tells the customer why. Delete is the cleanup afterwards, for a record that should not be
    // on the books at all, which is why the endpoint is the owner's alone.
    //
    // Whatever the order still holds is handed back first, so deleting it can never strand stock bound to an
    // order nothing points at any more. The two pools part ways here, and deliberately: a seat on a shared
    // account is reusable once its holder is off it, while a one-off credential that was already handed over
    // cannot be un-handed, so that one leaves rotation instead of going back up for sale.
    public bool DeleteOrder(int id) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id }, tx);
            if (oj is null) return false;

            foreach (var accJson in conn.Query<string>("SELECT DataJson FROM StockAccounts", transaction: tx).ToList())
            {
                var acc = Deserialize<StockAccount>(accJson)!;
                var mine = acc.Slots.Where(s => s.OrderId == id).ToList();
                if (mine.Count == 0) continue;
                foreach (var slot in mine)
                {
                    slot.Status = StockItemStatus.Available;
                    slot.OrderId = null; slot.UnitId = null; slot.DeliveredAtUtc = null;
                }
                UpsertStockAccount(conn, tx, acc);
            }

            foreach (var row in conn.Query("SELECT Id, DataJson FROM StockItems", transaction: tx).ToList())
            {
                var item = Deserialize<StockItem>((string)row.DataJson)!;
                if (item.OrderId != id) continue;
                var wasDelivered = item.Status == StockItemStatus.Delivered;
                item.Status = wasDelivered ? StockItemStatus.Disabled : StockItemStatus.Available;
                if (wasDelivered) item.Note = "سفارش حذف شد — این اکانت قبلاً تحویل شده بود.";
                item.OrderId = null; item.UnitId = null;
                var itemJson = Serialize(item);
                conn.Execute("UPDATE StockItems SET Status=@s, DataJson=@d WHERE Id=@id",
                    new { s = (int)item.Status, d = itemJson, id = item.Id }, tx);
                AppendOutbox(conn, tx, "StockItems", item.Id, SyncOp.Upsert, itemJson);
            }

            // Seat-info submissions address their order by id; left behind they would point at nothing.
            foreach (var subId in conn.Query<long>("SELECT Id FROM SeatSubmissions WHERE OrderId = @id", new { id }, tx).ToList())
            {
                conn.Execute("DELETE FROM SeatSubmissions WHERE Id = @subId", new { subId }, tx);
                AppendOutbox(conn, tx, "SeatSubmissions", subId, SyncOp.Delete, null);
            }

            conn.Execute("DELETE FROM Orders WHERE Id = @id", new { id }, tx);
            AppendOutbox(conn, tx, "Orders", id, SyncOp.Delete, null);
            return true;
        });

    private void UpsertOrder(SqliteConnection conn, SqliteTransaction tx, Order o)
    {
        var json = Serialize(o);
        conn.Execute(@"
INSERT INTO Orders (Id, UserId, Status, Code, Date, DataJson)
VALUES (@Id, @UserId, @Status, @Code, @Date, @DataJson)
ON CONFLICT(Id) DO UPDATE SET
    UserId=excluded.UserId, Status=excluded.Status, Code=excluded.Code, Date=excluded.Date, DataJson=excluded.DataJson;",
            new { o.Id, o.UserId, Status = (int)o.Status, o.Code, o.Date, DataJson = json }, tx);
        AppendOutbox(conn, tx, "Orders", o.Id, SyncOp.Upsert, json);
    }

    private static AppUser? LoadUser(SqliteConnection conn, SqliteTransaction tx, int id)
    {
        var j = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Id = @id", new { id }, tx);
        return j is null ? null : Deserialize<AppUser>(j);
    }

    // Recomputes the buyer's derived order stats from the live Orders table (mirrors RefreshUserOrderStats).
    private void RefreshUserStats(SqliteConnection conn, SqliteTransaction tx, int userId)
    {
        var u = LoadUser(conn, tx, userId);
        if (u is null) return;
        u.Orders = conn.ExecuteScalar<int>(
            "SELECT COUNT(1) FROM Orders WHERE UserId = @id AND Status <> @cancelled",
            new { id = userId, cancelled = (int)OrderStatus.Cancelled }, tx);
        u.TotalSpent = conn.ExecuteScalar<long?>(
            "SELECT SUM(json_extract(DataJson,'$.Total')) FROM Orders WHERE UserId = @id AND Status = @completed",
            new { id = userId, completed = (int)OrderStatus.Completed }, tx) ?? 0;
        UpsertUser(conn, tx, u);
    }

    private static void AppendOrderHistory(Order o, OrderStatus from, OrderStatus to, string? changedBy, string? reason) =>
        o.History.Add(new OrderStatusHistory
        {
            Id = (o.History.Count == 0 ? 0 : o.History.Max(h => h.Id)) + 1,
            OrderId = o.Id,
            ChangedByUsername = string.IsNullOrWhiteSpace(changedBy) ? "سیستم" : changedBy!.Trim(),
            FromStatus = from,
            ToStatus = to,
            Reason = string.IsNullOrWhiteSpace(reason) ? null : reason!.Trim(),
            ChangedAtUtc = DateTime.UtcNow,
        });

    // Raises a composed notice inside the caller's transaction, so it commits with the change that caused it.
    private void Notify(SqliteConnection conn, SqliteTransaction tx, int? userId, Notice notice) =>
        AddNotificationTx(conn, tx, userId, notice.Title, notice.Body, notice.Link);

    private void AddNotificationTx(SqliteConnection conn, SqliteTransaction tx, int? userId, string title, string body, string? link)
    {
        var n = new Notification
        {
            UserId = userId, Title = title, Body = body, Link = link, CreatedAtUtc = DateTime.UtcNow.ToString("o"),
        };
        var id = conn.ExecuteScalar<long>(
            "INSERT INTO Notifications (UserId, DataJson) VALUES (@UserId, @DataJson); SELECT last_insert_rowid();",
            new { UserId = userId, DataJson = Serialize(n) }, tx);
        n.Id = (int)id;
        var json = Serialize(n);
        conn.Execute("UPDATE Notifications SET DataJson = @DataJson WHERE Id = @Id", new { DataJson = json, n.Id }, tx);
        AppendOutbox(conn, tx, "Notifications", n.Id, SyncOp.Upsert, json);
    }

    // Pays the referrer their commission when a referred buyer's order is completed. Runs inside the caller's
    // transaction so the wallet credit + earning record + transaction row commit atomically with the order.
    private void CreditReferralTx(SqliteConnection conn, SqliteTransaction tx, Order order, PricingSettings settings)
    {
        var buyer = LoadUser(conn, tx, order.UserId);
        if (buyer?.ReferredBy is not int referrerId) return;
        var referrer = LoadUser(conn, tx, referrerId);
        if (referrer is null) return;

        var percent = settings.ReferralCommissionPercent;
        if (percent <= 0) return;
        var commission = (long)Math.Round(order.Total * (double)percent / 100.0, MidpointRounding.AwayFromZero);
        if (commission <= 0) return;

        referrer.Wallet += commission;
        UpsertUser(conn, tx, referrer);

        var earning = new ReferralEarning
        {
            ReferrerId = referrerId, ReferredName = order.UserName, OrderCode = order.Code,
            OrderAmount = order.Total, Commission = commission, Date = Today(),
        };
        var earningId = (int)conn.ExecuteScalar<long>(
            "INSERT INTO ReferralEarnings (ReferrerId, DataJson) VALUES (@ReferrerId, @DataJson); SELECT last_insert_rowid();",
            new { ReferrerId = referrerId, DataJson = Serialize(earning) }, tx);
        var earningJson = Serialize(earning);
        conn.Execute("UPDATE ReferralEarnings SET DataJson = @d WHERE Id = @id", new { d = earningJson, id = earningId }, tx);
        AppendOutbox(conn, tx, "ReferralEarnings", earningId, SyncOp.Upsert, earningJson);

        var referrerName = string.IsNullOrWhiteSpace(referrer.Name) ? referrer.Username : referrer.Name;
        InsertTransaction(conn, tx, new Transaction
        {
            UserId = referrerId, UserName = referrerName, Type = TxTypes.Referral, Amount = commission,
            Status = TxStatus.Approved, Method = "سیستمی", ApprovedVia = "referral", Date = Today(),
        });
    }

    public Order? SetOrderStatus(int id, OrderStatus status, string? changedBy = null, string? reason = null) =>
        WriteTx<Order?>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id }, tx);
            if (oj is null) return null;
            var o = Deserialize<Order>(oj)!;
            SetOrderStatusInTx(conn, tx, o, status, changedBy, reason);
            return o;
        });

    public OrderActionResult ApproveOrderPayment(int id, string? approvedBy) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id }, tx);
            if (oj is null) return new OrderActionResult(null, "سفارش یافت نشد.");
            var o = Deserialize<Order>(oj)!;
            // Checked in the same write as the approval: a receipt rejected in Telegram a moment ago cancelled
            // this order, and approving it now would bring it back with no payment behind it.
            if (o.Status != OrderStatus.PendingApproval) return new OrderActionResult(null, PaymentAlreadySettled(conn, tx, o));
            var payment = SetOrderStatusInTx(conn, tx, o, OrderStatus.Preparing, approvedBy, "تأیید رسید");
            return new OrderActionResult(o, null, payment);
        });

    // Why an order can no longer have its payment decided — preferring to say where its receipt was decided.
    private string PaymentAlreadySettled(SqliteConnection conn, SqliteTransaction tx, Order o)
    {
        var payment = conn.Query<string>(@"
SELECT DataJson FROM Transactions
WHERE json_extract(DataJson,'$.OrderCode') = @code AND json_extract(DataJson,'$.Type') = @type
ORDER BY Id DESC LIMIT 1;", new { code = o.Code, type = TxTypes.OrderPayment }, tx)
            .Select(j => Deserialize<Transaction>(j)!).FirstOrDefault();
        if (payment is { Status: not TxStatus.Pending })
            return Services.DecisionVia.AlreadyDecided("رسید این سفارش", Services.DecisionVia.Outcome(payment.Status),
                Services.DecisionVia.Describe(payment.ApprovedVia, payment.DecidedBy));
        return o.Status == OrderStatus.Cancelled
            ? "این سفارش قبلاً لغو شده است."
            : "پرداخت این سفارش قبلاً تأیید شده و دیگر در انتظار بررسی نیست.";
    }

    // The status change itself. Moving to «آماده‌سازی» approves the order's pending receipt with it; that receipt
    // is returned so the caller can update its Telegram message.
    private Transaction? SetOrderStatusInTx(SqliteConnection conn, SqliteTransaction tx, Order o, OrderStatus status,
        string? changedBy, string? reason)
    {
        Transaction? approvedPayment = null;
        var settings = ReadSingleton<PricingSettings>(conn, tx, PricingKey);

        var from = o.Status;
        var wasCompleted = o.Status == OrderStatus.Completed;
        o.Status = status;
        if (status == OrderStatus.Completed) { o.DeliveredAtUtc ??= DateTime.UtcNow; EnsureInvoiceNumber(conn, tx, o); }

        // approving the order verifies its linked card-to-card payment too.
        if (status == OrderStatus.Preparing)
        {
            var tj = conn.QueryFirstOrDefault<string>(@"
SELECT DataJson FROM Transactions
WHERE Status = @pending
  AND json_extract(DataJson,'$.OrderCode') = @code
  AND json_extract(DataJson,'$.Type')      = @type
LIMIT 1;",
                new { pending = (int)TxStatus.Pending, code = o.Code, type = TxTypes.OrderPayment }, tx);
            if (tj is not null)
            {
                var t = Deserialize<Transaction>(tj)!;
                t.Status = TxStatus.Approved;
                t.ApprovedVia = Services.DecisionVia.Site;
                t.DecidedBy = changedBy;
                t.DecidedAtUtc = DateTime.UtcNow;
                var tjson = Serialize(t);
                conn.Execute("UPDATE Transactions SET Status = @s, DataJson = @d WHERE Id = @Id",
                    new { s = (int)t.Status, d = tjson, t.Id }, tx);
                AppendOutbox(conn, tx, "Transactions", t.Id, SyncOp.Upsert, tjson);
                approvedPayment = t;
            }
        }

        if (status == OrderStatus.Completed && !wasCompleted) CreditReferralTx(conn, tx, o, settings);
        if (from != status) AppendOrderHistory(o, from, status, changedBy, reason);
        UpsertOrder(conn, tx, o);
        RefreshUserStats(conn, tx, o.UserId);
        return approvedPayment;
    }

    // Records the in-site delivery content for an order and marks it completed (credits referral, stamps the
    // delivery time, notifies the customer) — all atomic.
    public Order? DeliverOrder(int id, string content, string? changedBy = null) =>
        WriteTx<Order?>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id }, tx);
            if (oj is null) return null;
            var o = Deserialize<Order>(oj)!;
            var settings = ReadSingleton<PricingSettings>(conn, tx, PricingKey);

            var from = o.Status;
            o.DeliveryContent = content;
            o.DeliveredAt = Today();
            o.DeliveredAtUtc ??= DateTime.UtcNow;
            var wasCompleted = o.Status == OrderStatus.Completed;
            o.Status = OrderStatus.Completed;
            EnsureInvoiceNumber(conn, tx, o);
            if (!wasCompleted) CreditReferralTx(conn, tx, o, settings);
            if (from != OrderStatus.Completed) AppendOrderHistory(o, from, OrderStatus.Completed, changedBy, "تحویل سفارش");
            UpsertOrder(conn, tx, o);
            RefreshUserStats(conn, tx, o.UserId);
            Notify(conn, tx, o.UserId, OrderNotices.Ready(o));
            return o;
        });

    // Cancels an order: restores stock and, if already paid, refunds the wallet minus the cancellation penalty
    // — the stock restore + refund + transaction all commit together (or roll back together).
    // applyPenalty: false for a cancellation the customer didn't choose (staff rejecting a receipt/order) —
    // penalising them for our own decision would be wrong.
    public OrderActionResult CancelOrder(int id, string? changedBy = null, string? reason = null, bool applyPenalty = true,
        bool onlyIfAwaitingPayment = false) =>
        WriteTx<OrderActionResult>((conn, tx) => CancelOrderInTx(conn, tx, id, changedBy, reason, applyPenalty, onlyIfAwaitingPayment));

    // The cancel body, callable from inside an existing write transaction. SetTransactionStatus rejects a
    // receipt while already holding one, and nesting WriteTx would deadlock — so both share this.
    // settlePayment: close the order's still-pending receipt along with it. False only when the receipt's own
    // rejection is what is cancelling the order (ApplyTransactionStatus), which settles that receipt itself.
    private OrderActionResult CancelOrderInTx(SqliteConnection conn, SqliteTransaction tx, int id,
        string? changedBy, string? reason, bool applyPenalty, bool onlyIfAwaitingPayment = false, bool settlePayment = true)
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id }, tx);
            if (oj is null) return new OrderActionResult(null, "سفارش یافت نشد.");
            var o = Deserialize<Order>(oj)!;
            if (o.Status == OrderStatus.Cancelled) return new OrderActionResult(null, "این سفارش قبلاً لغو شده است.");
            if (onlyIfAwaitingPayment && o.Status != OrderStatus.PendingApproval)
                return new OrderActionResult(null, PaymentAlreadySettled(conn, tx, o));
            if (o.Status == OrderStatus.Completed) return new OrderActionResult(null, "سفارش تکمیل‌شده قابل لغو نیست.");
            // Delivered accounts can't be taken back, so an order whose every unit is already delivered has
            // nothing left to cancel.
            if (o.Units.Count > 0 && o.Units.All(u => u.Delivered))
                return new OrderActionResult(null, "همه‌ی اکانت‌های این سفارش تحویل شده‌اند و قابل لغو نیست.");
            var settings = ReadSingleton<PricingSettings>(conn, tx, PricingKey);
            var from = o.Status;

            // Restore stock only for the seats NOT yet handed over — a delivered unit keeps its stock spent.
            foreach (var line in o.Items)
            {
                var pj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Products WHERE Id = @pid", new { pid = line.ProductId }, tx);
                if (pj is null) continue;
                var p = Deserialize<Product>(pj)!;
                if (p.IsPanelProvisioned) continue;   // never spent a counter, so nothing to give back
                p.Stock += OrderRules.UndeliveredQuantity(o, line);
                UpsertProduct(conn, tx, p);
            }
            // A capped V2Ray plan gets its places back for whatever is still outstanding. A REJECTED unit's
            // slot was already released by RejectUnit — including it here would free the same slot twice,
            // letting the plan oversell past its real cap.
            ReleaseV2RayPlanSlots(conn, tx, o.Units
                .Where(u => !u.Delivered && !u.Rejected && u.PlanId is int && IsV2RayUnit(conn, tx, u))
                .Select(u => (u.PlanId!.Value, 1)));
            ReleaseWireGuardPlanSlots(conn, tx, o.Units
                .Where(u => !u.Delivered && !u.Rejected && u.PlanId is int && IsWireGuardUnit(conn, tx, u))
                .Select(u => (u.PlanId!.Value, 1)));
            // Put back any seats still merely reserved for a still-outstanding unit (no-op for the item pool).
            // A rejected unit's reservation was already released by RejectUnit.
            foreach (var u in o.Units.Where(u => !u.Delivered && !u.Rejected))
                UpdateReservedSlots(conn, tx, o.Id, u.Id, slot =>
                {
                    slot.Status = StockItemStatus.Available; slot.OrderId = null; slot.UnitId = null;
                });

            // The buyer keeps whatever was already delivered, so its value is NOT refundable. A REJECTED
            // unit was already refunded at the moment it was rejected — RefundedAmount is that payout's own
            // ledger entry, so it must be excluded here too, or the same money goes out twice.
            var settledValue = o.Units.Where(u => u.Delivered).Sum(u => UnitRefundAmount(o, u))
                + o.Units.Where(u => u.Rejected).Sum(u => u.RefundedAmount);
            // refund what was actually collected (full total once Preparing, else the wallet portion) MINUS the
            // value already settled (delivered, kept by the buyer — or rejected, already refunded).
            var collected = Math.Max(0, (o.Status == OrderStatus.Preparing ? o.Total : o.WalletPaid) - settledValue);
            if (collected > 0)
            {
                var buyer = LoadUser(conn, tx, o.UserId);
                if (buyer is not null)
                {
                    var penalty = applyPenalty ? settings.CancellationPenaltyPercent : 0;
                    var penaltyAmount = (long)Math.Round(collected * (double)penalty / 100.0, MidpointRounding.AwayFromZero);
                    var refund = Math.Max(0, collected - penaltyAmount);
                    buyer.Wallet += refund;
                    UpsertUser(conn, tx, buyer);

                    var name = string.IsNullOrWhiteSpace(buyer.Name) ? buyer.Username : buyer.Name;
                    InsertTransaction(conn, tx, new Transaction
                    {
                        UserId = buyer.Id, UserName = name, Type = TxTypes.Refund, Amount = refund,
                        Status = TxStatus.Approved, Method = "کیف پول", ApprovedVia = "refund", Date = Today(),
                    });
                }
            }

            // Give the coupon back. Placing the order consumed a use (ConsumeDiscountTx); cancelling it means
            // that sale never happened, so a single-use code the buyer spent here must not stay spent — they
            // would otherwise get their money back and lose the code with it.
            ReleaseDiscountTx(conn, tx, o.DiscountCode);

            // The receipt that was paying for it is no longer waiting on anyone: close it, so it can't be approved
            // later in the receipts group for an order that no longer exists.
            var settledPayment = settlePayment ? ClosePendingPayment(conn, tx, o, changedBy, reason) : null;

            o.Status = OrderStatus.Cancelled;
            AppendOrderHistory(o, from, OrderStatus.Cancelled, changedBy, reason ?? "لغو سفارش");
            UpsertOrder(conn, tx, o);
            RefreshUserStats(conn, tx, o.UserId);
            return new OrderActionResult(o, null, settledPayment);
        }

    // Marks a cancelled order's pending receipt rejected, with the cancellation as its reason. No customer
    // notification of its own: the cancellation already says it all.
    private Transaction? ClosePendingPayment(SqliteConnection conn, SqliteTransaction tx, Order o, string? changedBy, string? reason)
    {
        var tj = conn.QueryFirstOrDefault<string>(@"
SELECT DataJson FROM Transactions
WHERE Status = @pending
  AND json_extract(DataJson,'$.OrderCode') = @code
  AND json_extract(DataJson,'$.Type')      = @type
LIMIT 1;", new { pending = (int)TxStatus.Pending, code = o.Code, type = TxTypes.OrderPayment }, tx);
        if (tj is null) return null;
        var t = Deserialize<Transaction>(tj)!;
        t.Status = TxStatus.Rejected;
        t.ApprovedVia = Services.DecisionVia.Site;
        t.DecidedBy = changedBy;
        t.DecidedAtUtc = DateTime.UtcNow;
        t.Note = string.IsNullOrWhiteSpace(reason) ? "سفارش لغو شد" : $"سفارش لغو شد: {reason}";
        var json = Serialize(t);
        conn.Execute("UPDATE Transactions SET Status = @s, DataJson = @d WHERE Id = @Id", new { s = (int)t.Status, d = json, t.Id }, tx);
        AppendOutbox(conn, tx, "Transactions", t.Id, SyncOp.Upsert, json);
        return t;
    }


    // ── Orders: remaining ───────────────────────────────────────────────────────────────────────────────
    public void RefreshAllUserOrderStats() =>
        WriteTx<object?>((conn, tx) =>
        {
            foreach (var uid in conn.Query<int>("SELECT Id FROM Users", transaction: tx).ToList())
                RefreshUserStats(conn, tx, uid);
            return null;
        });

    public Order? SaveUnitDraft(int orderId, int unitId, string content, string? changedBy = null) =>
        WriteTx<Order?>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return null;
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null || unit.Delivered) return null;
            unit.DeliveryContent = content; unit.HandledBy = changedBy;
            UpsertOrder(conn, tx, o);
            return o;
        });

    public bool UpdateDeliveredUnitContent(int orderId, int unitId, string content) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return false;
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null || !unit.Delivered || unit.DeliveryContent == content) return false;
            unit.DeliveryContent = content;
            if (o.Status == OrderStatus.Completed) o.DeliveryContent = OrderRules.AggregateDeliveryContent(o);
            UpsertOrder(conn, tx, o);
            return true;
        });

    // Attaches (or updates) the V2Ray account provisioned for one unit. Kept separate from DeliverUnit so a
    // failed attempt can record why without delivering anything, and so a retry that finally succeeds writes
    // the account before the unit is marked delivered.
    public bool SetUnitV2Ray(int orderId, int unitId, V2RayAccount account) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return false;
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null) return false;

            unit.V2Ray = account;
            UpsertOrder(conn, tx, o);
            return true;
        });

    public bool SetUnitWireGuard(int orderId, int unitId, WireGuardAccount account) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return false;
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null) return false;

            unit.WireGuard = account;
            UpsertOrder(conn, tx, o);
            return true;
        });

    // Same lookup as FindUnitByV2RayToken, on the WireGuard account instead. Tokens share one shape, so a
    // token is either one or the other and the two lookups never both answer.
    public (Order order, OrderUnit unit)? FindUnitByWireGuardToken(string token)
    {
        if (!IsV2RayToken(token)) return null;
        using var conn = OpenConnection();
        var rows = conn.Query<string>(
            "SELECT DataJson FROM Orders WHERE DataJson LIKE '%' || @token || '%'", new { token });
        foreach (var json in rows)
        {
            var order = Deserialize<Order>(json)!;
            var unit = order.Units.FirstOrDefault(u =>
                u.WireGuard is not null && string.Equals(u.WireGuard.Token, token, StringComparison.Ordinal));
            if (unit is not null) return (order, unit);
        }
        return null;
    }

    public IReadOnlyList<WireGuardServiceRef> GetWireGuardServices()
    {
        using var conn = OpenConnection();
        var services = new List<WireGuardServiceRef>();
        foreach (var json in conn.Query<string>("SELECT DataJson FROM Orders WHERE Status=@s", new { s = (int)OrderStatus.Completed })
                     .Concat(conn.Query<string>("SELECT DataJson FROM Orders WHERE Status=@s", new { s = (int)OrderStatus.Preparing })))
        {
            var order = Deserialize<Order>(json)!;
            foreach (var unit in order.Units)
            {
                if (unit.WireGuard is not { ClientId: > 0, Token.Length: > 0 } a) continue;
                if (a.PanelDeletedAtUtc is not null) continue;
                services.Add(new WireGuardServiceRef(
                    order.Id, unit.Id, order.Code, order.UserId,
                    a.PanelId, a.ClientId, a.Name, a.Token,
                    a.ExpiresAtUtc, a.VolumeGb,
                    a.ExpiryWarnSentUtc is not null, a.VolumeWarnSentUtc is not null));
            }
        }
        return services;
    }

    public V2RayNotifyTarget? ClaimWireGuardWarning(int orderId, int unitId, bool expiry, bool volume, string expiresFa, string remainingFa) =>
        WriteTx<V2RayNotifyTarget?>((conn, tx) =>
        {
            if (!expiry && !volume) return null;
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return null;
            var order = Deserialize<Order>(oj)!;
            var unit = order.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit?.WireGuard is not { } account) return null;

            var claimExpiry = expiry && account.ExpiryWarnSentUtc is null;
            var claimVolume = volume && account.VolumeWarnSentUtc is null;
            if (!claimExpiry && !claimVolume) return null;

            var now = DateTime.UtcNow;
            if (claimExpiry) account.ExpiryWarnSentUtc = now;
            if (claimVolume) account.VolumeWarnSentUtc = now;

            var user = LoadUser(conn, tx, order.UserId);
            UpsertOrder(conn, tx, order);
            if (user is null) return null;

            Notify(conn, tx, user.Id, OrderNotices.PanelServiceRunningOut(
                order.Code, $"/wg/{account.Token}", claimExpiry ? expiresFa : null, claimVolume ? remainingFa : null));
            return new V2RayNotifyTarget(user.Id, user.Email, order.Code, account.Token);
        });

    public V2RayNotifyTarget? MarkWireGuardPanelDeleted(int orderId, int unitId, string reason, bool notify) =>
        WriteTx<V2RayNotifyTarget?>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return null;
            var order = Deserialize<Order>(oj)!;
            var unit = order.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit?.WireGuard is not { } account) return null;
            if (account.PanelDeletedAtUtc is not null) return null;

            account.PanelDeletedAtUtc = DateTime.UtcNow;
            account.PanelDeletedReason = reason;

            var user = notify ? LoadUser(conn, tx, order.UserId) : null;
            UpsertOrder(conn, tx, order);
            if (user is null) return null;

            Notify(conn, tx, user.Id, OrderNotices.V2RayRemoved(order.Code));
            return new V2RayNotifyTarget(user.Id, user.Email, order.Code, account.Token);
        });

    // Which catalogue a unit's plan id belongs to, read off its product. Needed wherever a plan slot is
    // released, because the two catalogues number their plans independently.
    private static bool IsV2RayUnit(SqliteConnection conn, SqliteTransaction tx, OrderUnit unit) =>
        LoadProductLink(conn, tx, unit.ProductId) is { V2RayCategoryId: > 0 };

    private static bool IsWireGuardUnit(SqliteConnection conn, SqliteTransaction tx, OrderUnit unit) =>
        LoadProductLink(conn, tx, unit.ProductId) is { V2RayCategoryId: <= 0, WireGuardCategoryId: > 0 };

    private static Product? LoadProductLink(SqliteConnection conn, SqliteTransaction tx, int productId)
    {
        var pj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Products WHERE Id = @pid", new { pid = productId }, tx);
        return pj is null ? null : Deserialize<Product>(pj);
    }

    // The order unit a public config token belongs to, or null when the token is unknown. The token is the
    // only key the config page has, so the lookup deliberately reveals nothing else about the order.
    public (Order order, OrderUnit unit)? FindUnitByV2RayToken(string token)
    {
        // The caller is an ANONYMOUS request putting a raw path segment into a LIKE pattern, where '%' and
        // '_' are wildcards — not literals. A token of "%" matches every order row, so the query degrades to
        // a full table scan plus a deserialize of every order in the shop, and the time that takes leaks
        // whether a guessed prefix exists at all. Tokens are exactly 32 lowercase hex characters
        // (V2RayFulfillmentService.NewToken), so anything else is refused before it reaches SQLite: no
        // wildcard can survive the check, and an unknown token costs one indexed miss instead of a scan.
        if (!IsV2RayToken(token)) return null;
        using var conn = OpenConnection();
        // The token lives inside the unit JSON; SQLite filters the obvious non-matches before we deserialize.
        var rows = conn.Query<string>(
            "SELECT DataJson FROM Orders WHERE DataJson LIKE '%' || @token || '%'", new { token });
        foreach (var json in rows)
        {
            var order = Deserialize<Order>(json)!;
            var unit = order.Units.FirstOrDefault(u =>
                u.V2Ray is not null && string.Equals(u.V2Ray.Token, token, StringComparison.Ordinal));
            if (unit is not null) return (order, unit);
        }
        return null;
    }

    // The exact shape V2RayFulfillmentService.NewToken produces: 16 random bytes as lowercase hex.
    private static bool IsV2RayToken(string? token) =>
        token is { Length: 32 } && token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    // Every V2Ray account the shop is still responsible for, flattened for the monitor.
    //
    // Only units with a token are returned. A renewal's own unit mirrors the account it extended but holds no
    // token of its own (see V2RayFulfillmentService.RenewAsync), and including it would have the monitor
    // evaluate — and warn about, and delete — the same live service once per renewal it has ever had.
    // Accounts already known to be off the panel are skipped: there is nothing left to watch.
    public IReadOnlyList<V2RayServiceRef> GetV2RayServices()
    {
        using var conn = OpenConnection();
        var services = new List<V2RayServiceRef>();
        foreach (var json in conn.Query<string>("SELECT DataJson FROM Orders WHERE Status=@s", new { s = (int)OrderStatus.Completed })
                     .Concat(conn.Query<string>("SELECT DataJson FROM Orders WHERE Status=@s", new { s = (int)OrderStatus.Preparing })))
        {
            var order = Deserialize<Order>(json)!;
            foreach (var unit in order.Units)
            {
                if (unit.V2Ray is not { Uuid.Length: > 0, Token.Length: > 0 } a) continue;
                if (a.PanelDeletedAtUtc is not null) continue;
                services.Add(new V2RayServiceRef(
                    order.Id, unit.Id, order.Code, order.UserId,
                    a.PanelId, a.Email, a.Token,
                    a.ExpiresAtUtc, a.VolumeGb,
                    a.ExpiryWarnSentUtc is not null, a.VolumeWarnSentUtc is not null));
            }
        }
        return services;
    }

    // Claims the warnings that are due for one service and posts the in-app notice, all under the write lock
    // and persisted before returning — so a restart, a second sweep, or the other server in the cluster can
    // never send the same warning twice. Returns who to email, or null when there was nothing left to claim.
    //
    // Both warnings landing in one pass produce ONE message covering both, rather than two arriving seconds
    // apart saying much the same thing.
    public V2RayNotifyTarget? ClaimV2RayWarning(int orderId, int unitId, bool expiry, bool volume, string expiresFa, string remainingFa) =>
        WriteTx<V2RayNotifyTarget?>((conn, tx) =>
        {
            if (!expiry && !volume) return null;
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return null;
            var order = Deserialize<Order>(oj)!;
            var unit = order.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit?.V2Ray is not { } account) return null;

            // Re-checked inside the transaction: the flags may have been set since the sweep read them.
            var claimExpiry = expiry && account.ExpiryWarnSentUtc is null;
            var claimVolume = volume && account.VolumeWarnSentUtc is null;
            if (!claimExpiry && !claimVolume) return null;

            var now = DateTime.UtcNow;
            if (claimExpiry) account.ExpiryWarnSentUtc = now;
            if (claimVolume) account.VolumeWarnSentUtc = now;

            var user = LoadUser(conn, tx, order.UserId);
            UpsertOrder(conn, tx, order);
            if (user is null) return null;

            Notify(conn, tx, user.Id, OrderNotices.V2RayRunningOut(
                order.Code, account.Token, claimExpiry ? expiresFa : null, claimVolume ? remainingFa : null));
            return new V2RayNotifyTarget(user.Id, user.Email, order.Code, account.Token);
        });

    // Records that an account is no longer on the panel. `notify` is on when WE removed it — the customer is
    // told their service has ended — and off when the sweep merely noticed it was already gone, which is an
    // operator's doing and not ours to announce.
    public V2RayNotifyTarget? MarkV2RayPanelDeleted(int orderId, int unitId, string reason, bool notify) =>
        WriteTx<V2RayNotifyTarget?>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return null;
            var order = Deserialize<Order>(oj)!;
            var unit = order.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit?.V2Ray is not { } account) return null;
            if (account.PanelDeletedAtUtc is not null) return null;   // another pass already recorded it

            account.PanelDeletedAtUtc = DateTime.UtcNow;
            account.PanelDeletedReason = reason;

            var user = notify ? LoadUser(conn, tx, order.UserId) : null;
            UpsertOrder(conn, tx, order);
            if (user is null) return null;

            Notify(conn, tx, user.Id, OrderNotices.V2RayRemoved(order.Code));
            return new V2RayNotifyTarget(user.Id, user.Email, order.Code, account.Token);
        });

    public (Order? order, bool justCompleted) DeliverUnit(int orderId, int unitId, string content, string? changedBy = null) =>
        WriteTx<(Order?, bool)>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return (null, false);
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null) return (null, false);
            // A cancelled order was already refunded, so handing its accounts over would give the buyer both
            // the money and the goods — and once every unit was delivered the settle branch below would flip
            // the order to Completed, quietly resurrecting a cancelled sale. Re-delivery of an already
            // COMPLETED order stays allowed: that is the panel's "ویرایش / ارسال مجدد".
            if (o.Status == OrderStatus.Cancelled) return (null, false);
            // Same for one account: rejected means refunded, and a refunded account is never handed over too —
            // whether the delivery comes from the panel, a bot, or the automatic deliverers.
            if (unit.Rejected) return (null, false);

            unit.DeliveryContent = content; unit.HandledBy = changedBy;
            if (!unit.Delivered) { unit.Delivered = true; unit.DeliveredAt = Today(); unit.DeliveredAtUtc = DateTime.UtcNow; }

            var justCompleted = false;
            // Every unit settled — delivered, or rejected-and-refunded — and at least one actually delivered.
            // A rejected account must not hold the order open forever.
            if (o.Units.Count > 0 && o.Units.All(u => u.Delivered || u.Rejected) && o.Units.Any(u => u.Delivered)
                && o.Status != OrderStatus.Completed)
            {
                var from = o.Status;
                // Only DELIVERED units have content; a rejected one would show the buyer an empty account.
                o.DeliveryContent = string.Join("\n\n", o.Units.Where(u => u.Delivered).OrderBy(u => u.UnitIndex)
                    .Select(u => o.Units.Count > 1 ? $"اکانت {u.UnitIndex}:\n{u.DeliveryContent}" : u.DeliveryContent));
                o.DeliveredAt = Today(); o.DeliveredAtUtc ??= DateTime.UtcNow; o.Status = OrderStatus.Completed;
                EnsureInvoiceNumber(conn, tx, o);
                CreditReferralTx(conn, tx, o, ReadSingleton<PricingSettings>(conn, tx, PricingKey));
                AppendOrderHistory(o, from, OrderStatus.Completed, changedBy, "تحویل همه‌ی اکانت‌ها");
                UpsertOrder(conn, tx, o);
                RefreshUserStats(conn, tx, o.UserId);
                Notify(conn, tx, o.UserId, OrderNotices.Ready(o));
                justCompleted = true;
            }
            else UpsertOrder(conn, tx, o);
            return (o, justCompleted);
        });

    public bool SetUnitWaitingForInventory(int orderId, int unitId, bool waiting) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id=@orderId", new { orderId }, tx);
            if (oj is null) return false;
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null || unit.WaitingForInventory == waiting) return false;
            unit.WaitingForInventory = waiting;
            UpsertOrder(conn, tx, o);
            return true;
        });

    // Approved orders that still have an undelivered unit — the pool the V2Ray provisioner sweeps. The
    // service decides which of those units are actually its own; this only narrows the scan to orders that
    // are in play.
    // Hands sold slots back to a capped V2Ray plan. Called when a purchase stops being a live commitment —
    // an order cancelled, or an account rejected before it was delivered — so a cap tracks what is actually
    // out there rather than counting a refunded sale forever. Never drops below zero.
    private void ReleaseV2RayPlanSlots(SqliteConnection conn, SqliteTransaction tx, IEnumerable<(int planId, int count)> released)
    {
        var wanted = released.Where(r => r.count > 0).GroupBy(r => r.planId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.count));
        if (wanted.Count == 0) return;

        var settings = ReadSingleton<V2RaySettings>(conn, tx, V2RayKey);
        var touched = false;
        foreach (var (planId, count) in wanted)
        {
            var plan = settings.Plans.FirstOrDefault(x => x.Id == planId);
            if (plan is null || plan.Quantity <= 0) continue;
            plan.Sold = Math.Max(0, plan.Sold - count);
            touched = true;
        }
        if (touched) WriteSingleton(conn, tx, V2RayKey, settings);
    }

    private void ReleaseWireGuardPlanSlots(SqliteConnection conn, SqliteTransaction tx, IEnumerable<(int planId, int count)> released)
    {
        var wanted = released.Where(r => r.count > 0).GroupBy(r => r.planId)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.count));
        if (wanted.Count == 0) return;

        var settings = ReadSingleton<WireGuardSettings>(conn, tx, WireGuardKey);
        var touched = false;
        foreach (var (planId, count) in wanted)
        {
            var plan = settings.Plans.FirstOrDefault(x => x.Id == planId);
            if (plan is null || plan.Quantity <= 0) continue;
            plan.Sold = Math.Max(0, plan.Sold - count);
            touched = true;
        }
        if (touched) WriteSingleton(conn, tx, WireGuardKey, settings);
    }

    public IReadOnlyList<Order> GetOrdersAwaitingV2Ray()
    {
        using var conn = OpenConnection();
        return conn.Query<string>("SELECT DataJson FROM Orders WHERE Status = @status ORDER BY Id",
                new { status = (int)OrderStatus.Preparing })
            .Select(j => Deserialize<Order>(j)!)
            .Where(o => o.Units.Any(u => !u.Delivered && !u.Rejected))
            .ToList();
    }

    public IReadOnlyList<Order> GetOrdersWaitingForInventory()
    {
        using var conn = OpenConnection();
        return conn.Query<string>("SELECT DataJson FROM Orders WHERE Status = @status ORDER BY Id",
                new { status = (int)OrderStatus.Preparing })
            .Select(j => Deserialize<Order>(j)!)
            .Where(o => o.Units.Any(u => u.WaitingForInventory && !u.Delivered && !u.Rejected))
            .ToList();
    }

    // What the buyer actually paid for ONE account: its plan price minus that account's share of the order's
    // discount. VAT and the gateway fee are deliberately excluded — a rejected account refunds the service
    // price only.
    // One shared rule for both stores — see StoreData.UnitRefundAmount.
    private static long UnitRefundAmount(Order order, OrderUnit unit) => OrderRules.UnitRefundAmount(order, unit);

    // Rejects ONE account of an order: refunds what the buyer paid for it, returns its stock, and leaves the
    // rest of the order alone. All of it inside one write transaction, so the refund and the flag land together
    // and a replayed reject can never pay twice.
    public (Order? order, long refunded, string? error) RejectUnit(int orderId, int unitId, string? reason, string? changedBy = null) =>
        WriteTx<(Order?, long, string?)>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id = orderId }, tx);
            if (oj is null) return (null, 0, "سفارش یافت نشد.");
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null) return (null, 0, "اکانت یافت نشد.");
            // Cancelling the whole order already refunded what was collected and put the stock back, but it
            // does NOT mark the units rejected — so without this guard the per-account reject would pay a
            // second time and restock again. Reachable in practice: the Telegram reject button stays tappable
            // on an old message long after the order was cancelled from the panel.
            if (o.Status == OrderStatus.Cancelled) return (null, 0, "این سفارش قبلاً لغو و تسویه شده است.");
            if (unit.Delivered)
                return (null, 0, Services.DecisionVia.AlreadyDecided("اکانت", "تحویل", Services.DecisionVia.DescribeUnit(unit.HandledBy)));
            if (unit.Rejected)
                return (null, 0, Services.DecisionVia.AlreadyDecided("اکانت", "رد", Services.DecisionVia.DescribeUnit(unit.HandledBy)));

            var refund = UnitRefundAmount(o, unit);
            unit.Rejected = true;
            unit.RejectionReason = reason;
            unit.RejectedAtUtc = DateTime.UtcNow;
            unit.HandledBy = changedBy;
            unit.RefundedAmount = refund;

            // The account was never handed over, so its stock goes back on the shelf. A slot-fulfilled line is
            // one unit for the whole quantity, so it returns every seat it had claimed.
            var pj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Products WHERE Id = @pid", new { pid = unit.ProductId }, tx);
            if (pj is not null)
            {
                var p = Deserialize<Product>(pj)!;
                if (!p.IsPanelProvisioned)
                {
                    var line = o.Items.FirstOrDefault(i => i.ProductId == unit.ProductId && (i.Plan ?? "") == (unit.Plan ?? ""));
                    var unitsOfLine = Math.Max(1, o.Units.Count(u =>
                        u.ProductId == unit.ProductId && (u.Plan ?? "") == (unit.Plan ?? "")));
                    p.Stock += Math.Max(1, (line?.Quantity ?? 1) / unitsOfLine);
                    UpsertProduct(conn, tx, p);
                }
                else if (unit.PlanId is int rejectedPlan)
                {
                    if (p.V2RayCategoryId > 0) ReleaseV2RayPlanSlots(conn, tx, new[] { (rejectedPlan, 1) });
                    else ReleaseWireGuardPlanSlots(conn, tx, new[] { (rejectedPlan, 1) });
                }
            }
            // Any slots still held for this unit go back into rotation (no-op for item-pool products).
            UpdateReservedSlots(conn, tx, orderId, unitId, slot =>
            {
                slot.Status = StockItemStatus.Available;
                slot.OrderId = null;
                slot.UnitId = null;
            });

            if (refund > 0)
            {
                var buyer = LoadUser(conn, tx, o.UserId);
                if (buyer is not null)
                {
                    buyer.Wallet += refund;
                    UpsertUser(conn, tx, buyer);
                    var name = string.IsNullOrWhiteSpace(buyer.Name) ? buyer.Username : buyer.Name;
                    InsertTransaction(conn, tx, new Transaction
                    {
                        UserId = buyer.Id, UserName = name, Type = TxTypes.Refund, Amount = refund,
                        Status = TxStatus.Approved, Method = "کیف پول", ApprovedVia = "reject-unit",
                        OrderCode = o.Code, Date = Today(),
                    });
                    Notify(conn, tx, buyer.Id, OrderNotices.UnitRefunded(o, unit, refund, reason));
                }
            }

            SettleUnitsIfDone(conn, tx, o, changedBy);
            UpsertOrder(conn, tx, o);
            RefreshUserStats(conn, tx, o.UserId);
            return (o, refund, null);
        });

    // Closes an order once no account is still pending: all rejected → cancelled, otherwise completed (which
    // is what issues the invoice).
    private void SettleUnitsIfDone(SqliteConnection conn, SqliteTransaction tx, Order o, string? changedBy)
    {
        if (o.Units.Count == 0 || o.Status is OrderStatus.Completed or OrderStatus.Cancelled) return;
        if (!o.Units.All(u => u.Delivered || u.Rejected)) return;

        var from = o.Status;
        if (o.Units.All(u => u.Rejected))
        {
            o.Status = OrderStatus.Cancelled;
            AppendOrderHistory(o, from, OrderStatus.Cancelled, changedBy, "رد همه‌ی اکانت‌ها");
            Notify(conn, tx, o.UserId, OrderNotices.Cancelled(o));
        }
        else
        {
            o.DeliveryContent = string.Join("\n\n", o.Units.Where(u => u.Delivered).OrderBy(u => u.UnitIndex)
                .Select(u => o.Units.Count > 1 ? $"اکانت {u.UnitIndex}:\n{u.DeliveryContent}" : u.DeliveryContent));
            o.DeliveredAt = Today();
            o.DeliveredAtUtc ??= DateTime.UtcNow;
            o.Status = OrderStatus.Completed;
            EnsureInvoiceNumber(conn, tx, o);
            AppendOrderHistory(o, from, OrderStatus.Completed, changedBy, "تعیین تکلیف همه‌ی اکانت‌ها");
            Notify(conn, tx, o.UserId, OrderNotices.Ready(o));
            // This is a genuine first-time transition into Completed (the guard above already refused a
            // second call once o.Status is Completed), so it needs the same referral credit every other
            // completion path (SetOrderStatus, DeliverOrder, DeliverUnit) already gives — this one was
            // missing it, silently under-paying the referrer whenever an order finishes via a rejection
            // settling its last outstanding unit rather than a delivery.
            CreditReferralTx(conn, tx, o, ReadSingleton<PricingSettings>(conn, tx, PricingKey));
        }
    }

    // Atomic claim: the stamp is written inside the write transaction, so two concurrent approvals of the same
    // order can never both win and post the accounts twice.
    public bool TryClaimOrderBotNotification(int orderId) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id = orderId }, tx);
            if (oj is null) return false;
            var o = Deserialize<Order>(oj)!;
            if (o.OrderBotNotifiedAtUtc is not null) return false;
            o.OrderBotNotifiedAtUtc = DateTime.UtcNow;
            UpsertOrder(conn, tx, o);
            return true;
        });

    public bool TryClaimUnitBotNotification(int orderId, int unitId) =>
        WriteTx((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @id", new { id = orderId }, tx);
            if (oj is null) return false;
            var o = Deserialize<Order>(oj)!;
            var unit = o.Units.FirstOrDefault(u => u.Id == unitId);
            if (unit is null || unit.BotNotifiedAtUtc is not null) return false;
            unit.BotNotifiedAtUtc = DateTime.UtcNow;
            UpsertOrder(conn, tx, o);
            return true;
        });

    public IReadOnlyList<RenewalReminder> CollectDueRenewalReminders(int hoursBefore)
    {
        var due = new List<RenewalReminder>();
        if (hoursBefore <= 0) return due;
        WriteTx<object?>((conn, tx) =>
        {
            var now = DateTime.UtcNow;
            var window = TimeSpan.FromHours(hoursBefore);
            foreach (var row in conn.Query("SELECT Id, DataJson FROM Orders WHERE Status=@s", new { s = (int)OrderStatus.Completed }, tx).ToList())
            {
                var o = Deserialize<Order>((string)row.DataJson)!;
                if (o.DeliveredAtUtc is not DateTime delivered) continue;
                if (o.RenewalReminderSentUtc is not null) continue;
                var months = o.Items.Where(i => i.PlanMonths is int m && m > 0).Select(i => i.PlanMonths!.Value).DefaultIfEmpty(0).Max();
                if (months <= 0) continue;
                var expires = delivered.AddMonths(months);
                var remaining = expires - now;
                if (remaining <= TimeSpan.Zero || remaining > window) continue;

                var user = LoadUser(conn, tx, o.UserId);
                if (user is null) continue;

                o.RenewalReminderSentUtc = now;
                var expiresFa = JalaliDate(expires);
                var orderJson = Serialize(o);
                conn.Execute("UPDATE Orders SET DataJson=@d WHERE Id=@id", new { d = orderJson, id = (long)row.Id }, tx);
                AppendOutbox(conn, tx, "Orders", (long)row.Id, SyncOp.Upsert, orderJson);
                Notify(conn, tx, user.Id, OrderNotices.RenewalDue(o, expiresFa));
                due.Add(new RenewalReminder(user.Id, user.Email, o.Code, expiresFa));
            }
            return null;
        });
        return due;
    }

    public IReadOnlyList<ReferralEarning> GetReferralEarnings(int referrerId)
    {
        using var conn = OpenConnection();
        return conn.Query<string>("SELECT DataJson FROM ReferralEarnings WHERE ReferrerId=@referrerId", new { referrerId })
            .Select(j => Deserialize<ReferralEarning>(j)!).OrderByDescending(e => e.Date).ToList();
    }

    public int CountReferredUsers(int referrerId)
    {
        using var conn = OpenConnection();
        return conn.ExecuteScalar<int>("SELECT COUNT(1) FROM Users WHERE ReferredBy=@referrerId", new { referrerId });
    }

    private static string JalaliDate(DateTime dt)
    {
        var pc = new System.Globalization.PersianCalendar();
        var s = $"{pc.GetYear(dt):0000}/{pc.GetMonth(dt):00}/{pc.GetDayOfMonth(dt):00}";
        return new string(s.Select(ch => char.IsDigit(ch) ? (char)('۰' + (ch - '0')) : ch).ToArray());
    }
}
