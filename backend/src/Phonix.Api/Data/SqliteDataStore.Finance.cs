using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Phonix.Api.Models;
using Phonix.Api.Security;

namespace Phonix.Api.Data;

// Money: wallet credit/debit path, payment methods, transactions and their approval.
// Partial of SqliteDataStore -- split by domain the same way the JSON StoreData is (StoreOrders.cs etc.).
public sealed partial class SqliteDataStore
{
    // ── Money path (the ACID demonstration that replaces _gate) ────────────────────────────────────────

    // Files a withdrawal and HOLDS the funds immediately: balance check + debit + the pending transaction all
    // commit together, or none do. Two simultaneous withdrawals can't both pass the balance check and
    // overdraw, because IMMEDIATE serializes the writers — the second blocks at BEGIN until the first commits,
    // then re-reads the already-reduced balance. Same integrity the old `_gate` gave, without a global lock.
    public WithdrawalResult RequestWithdrawal(int userId, long amount, string destination) =>
        WriteTx<WithdrawalResult>((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Id = @userId", new { userId }, tx);
            if (json is null) return new WithdrawalResult(null, "کاربر یافت نشد.");
            var user = Deserialize<AppUser>(json)!;

            if (amount <= 0) return new WithdrawalResult(null, "مبلغ نامعتبر است.");
            if (user.Wallet < amount) return new WithdrawalResult(null, "موجودی کیف پول برای این برداشت کافی نیست.");

            user.Wallet -= amount;            // debit
            UpsertUser(conn, tx, user);       // persist the held balance

            var name = string.IsNullOrWhiteSpace(user.Name) ? user.Username : user.Name;
            var t = new Transaction
            {
                UserId = userId,
                UserName = name,
                Type = TxTypes.Withdraw,
                Amount = -amount,
                Status = TxStatus.Pending,
                Method = destination,
                Date = Today(),
            };
            var txId = conn.ExecuteScalar<long>(@"
INSERT INTO Transactions (UserId, Status, Date, DataJson) VALUES (@UserId, @Status, @Date, @DataJson);
SELECT last_insert_rowid();",
                new { t.UserId, Status = (int)t.Status, t.Date, DataJson = Serialize(t) }, tx);

            t.Id = (int)txId;
            var txJson = Serialize(t);
            conn.Execute("UPDATE Transactions SET DataJson = @DataJson WHERE Id = @Id",
                new { DataJson = txJson, t.Id }, tx);
            AppendOutbox(conn, tx, "Transactions", t.Id, SyncOp.Upsert, txJson);

            return new WithdrawalResult(t, null); // WriteTx COMMITs here → debit + pending tx persist atomically
        });

    // Mirrors StoreData.AddTransaction: assigns id (autoincrement), a TX-code, and the date, then rewrites
    // the payload so DataJson carries them. Caller supplies the open connection + transaction.
    private Transaction InsertTransaction(SqliteConnection conn, SqliteTransaction tx, Transaction t)
    {
        if (string.IsNullOrWhiteSpace(t.Date)) t.Date = Today();
        var id = conn.ExecuteScalar<long>(@"
INSERT INTO Transactions (UserId, Status, Date, DataJson) VALUES (@UserId, @Status, @Date, @DataJson);
SELECT last_insert_rowid();",
            new { t.UserId, Status = (int)t.Status, t.Date, DataJson = Serialize(t) }, tx);
        t.Id = (int)id;
        if (string.IsNullOrWhiteSpace(t.Code)) t.Code = $"TX-{9900 + t.Id}";
        var json = Serialize(t);
        conn.Execute("UPDATE Transactions SET DataJson = @DataJson WHERE Id = @Id",
            new { DataJson = json, t.Id }, tx);
        AppendOutbox(conn, tx, "Transactions", t.Id, SyncOp.Upsert, json);
        return t;
    }


    // ── Finance: payment methods ────────────────────────────────────────────────────────────────────────
    public IReadOnlyList<PaymentMethod> GetPaymentMethods() => Ordered(AllJson<PaymentMethod>("PaymentMethods"));
    public PaymentMethod? GetPaymentMethod(int id) => OneJson<PaymentMethod>("PaymentMethods", id);
    public PaymentMethod AddPaymentMethod(PaymentMethod m) { InsertJson("PaymentMethods", m, (x, id) => x.Id = id); return m; }
    public bool UpdatePaymentMethod(PaymentMethod m) { if (OneJson<PaymentMethod>("PaymentMethods", m.Id) is null) return false; return UpdateJson("PaymentMethods", m.Id, m); }
    public bool DeletePaymentMethod(int id) => DeleteRow("PaymentMethods", id);

    // ── Finance: transactions ───────────────────────────────────────────────────────────────────────────
    public IReadOnlyList<Transaction> GetTransactions(TxStatus? status = null)
    {
        using var conn = OpenConnection();
        var sql = "SELECT DataJson FROM Transactions";
        if (status is not null) sql += " WHERE Status = @status";
        sql += " ORDER BY Id DESC;";
        return conn.Query<string>(sql, new { status = status is null ? 0 : (int)status.Value }).Select(j => Deserialize<Transaction>(j)!).ToList();
    }

    // One page of transactions, paged in SQL — see GetOrdersPage. The ledger only ever grows, so this is the
    // table where reading everything to show twenty rows hurts first.
    public (IReadOnlyList<Transaction> Items, int Total) GetTransactionsPage(TxStatus? status, int page, int pageSize)
    {
        using var conn = OpenConnection();
        var where = status is null ? "" : " WHERE Status = @status";
        var args = new { status = status is null ? 0 : (int)status.Value, take = pageSize, skip = (page - 1) * pageSize };
        var total = conn.ExecuteScalar<int>($"SELECT COUNT(*) FROM Transactions{where}", args);
        var items = conn.Query<string>(
                $"SELECT DataJson FROM Transactions{where} ORDER BY Id DESC LIMIT @take OFFSET @skip", args)
            .Select(j => Deserialize<Transaction>(j)!).ToList();
        return (items, total);
    }
    public Transaction? GetTransaction(int id)
    {
        using var conn = OpenConnection();
        var j = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Transactions WHERE Id=@id", new { id });
        return j is null ? null : Deserialize<Transaction>(j);
    }
    public IReadOnlyList<Transaction> GetUserTransactions(int userId)
    {
        using var conn = OpenConnection();
        return conn.Query<string>("SELECT DataJson FROM Transactions WHERE UserId=@userId ORDER BY Id DESC", new { userId })
            .Select(j => Deserialize<Transaction>(j)!).ToList();
    }
    public Transaction AddTransaction(Transaction t) => WriteTx((conn, tx) => InsertTransaction(conn, tx, t));

    // Writes the reserved link onto the payment it belongs to. Only a transaction still waiting may take
    // one: a payment already decided must never grow a live payment link, which would invite a second
    // transfer for something already settled.
    public Transaction? AttachGatewayLink(int id, string provider, ResidLink link) =>
        WriteTx<Transaction?>((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Transactions WHERE Id=@id", new { id }, tx);
            if (json is null) return null;
            var t = Deserialize<Transaction>(json)!;
            if (t.Status != TxStatus.Pending) return null;
            t.GatewayProvider = provider;
            t.GatewayLinkId = link.Id;
            t.GatewayUrl = link.Url;
            t.GatewayAmountRial = link.TotalRial;
            t.GatewayExpiresAtUtc = link.ExpiresAtUtc;
            t.GatewayStatus = "pending";
            var updated = Serialize(t);
            conn.Execute("UPDATE Transactions SET DataJson=@d WHERE Id=@id", new { d = updated, id }, tx);
            AppendOutbox(conn, tx, "Transactions", id, SyncOp.Upsert, updated);
            return t;
        });

    // What the gateway last said about a link, recorded even when it changes nothing here — an expired or
    // cancelled link is why the customer is looking at a page that will not confirm, and staff deserve to
    // see that rather than guess.
    public bool SetGatewayStatus(int id, string status) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Transactions WHERE Id=@id", new { id }, tx);
            if (json is null) return false;
            var t = Deserialize<Transaction>(json)!;
            if (t.GatewayStatus == status) return false;
            t.GatewayStatus = status;
            var updated = Serialize(t);
            conn.Execute("UPDATE Transactions SET DataJson=@d WHERE Id=@id", new { d = updated, id }, tx);
            AppendOutbox(conn, tx, "Transactions", id, SyncOp.Upsert, updated);
            return true;
        });

    // Payments still waiting on the gateway, newest first, for the sweep that re-asks about links whose
    // confirmation never reached us. The provider is matched in SQL first: on a shop with a long history
    // this runs every minute, and deserializing every pending payment to throw nearly all of them away
    // would be a steady, pointless cost. The match in C# still decides — the SQL one only narrows.
    public IReadOnlyList<Transaction> GetPendingGatewayTransactions(string provider)
    {
        using var conn = OpenConnection();
        return conn.Query<string>(
                "SELECT DataJson FROM Transactions WHERE Status=@s AND DataJson LIKE @like ORDER BY Id DESC",
                new { s = (int)TxStatus.Pending, like = $"%\"GatewayProvider\":\"{provider}\"%" })
            .Select(j => Deserialize<Transaction>(j)!)
            .Where(t => string.Equals(t.GatewayProvider, provider, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    // One payment by its code. The gateway names a payment by the code it was given, and that arrives on a
    // public endpoint, so this has to be a single indexed-ish lookup rather than a scan of the whole table.
    public Transaction? GetTransactionByCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        using var conn = OpenConnection();
        var json = conn.QueryFirstOrDefault<string>(
            "SELECT DataJson FROM Transactions WHERE DataJson LIKE @like ORDER BY Id DESC LIMIT 1",
            new { like = $"%\"Code\":\"{code.Trim()}\"%" });
        var t = json is null ? null : Deserialize<Transaction>(json);
        // The LIKE is a prefilter on text, not a key: only an exact match on the field itself counts.
        return t is not null && string.Equals(t.Code, code.Trim(), StringComparison.OrdinalIgnoreCase) ? t : null;
    }

    public bool SetTransactionStatus(int id, TxStatus status, string via, string? note) =>
        WriteTx((conn, tx) =>
        {
            var ej = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Transactions WHERE Id=@id", new { id }, tx);
            if (ej is null) return false;
            ApplyTransactionStatus(conn, tx, Deserialize<Transaction>(ej)!, status, via, note);
            return true;
        });

    // A staff decision (panel or receipt bot). Only a Pending transaction can be decided, and the check happens in
    // the same write as the decision — so when the panel and the bot act at the same moment, exactly one wins and
    // the other is told it was already done.
    public Decision<Transaction> DecideTransaction(int id, TxStatus status, string via, string? note, string? by) =>
        WriteTx((conn, tx) =>
        {
            var ej = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Transactions WHERE Id=@id", new { id }, tx);
            if (ej is null) return new Decision<Transaction>(null, false);
            var e = Deserialize<Transaction>(ej)!;
            if (e.Status != TxStatus.Pending) return new Decision<Transaction>(e, false);
            e.DecidedBy = string.IsNullOrWhiteSpace(by) ? null : by.Trim();
            e.DecidedAtUtc = DateTime.UtcNow;
            ApplyTransactionStatus(conn, tx, e, status, via, note);
            return new Decision<Transaction>(e, true);
        });

    // Every effect of a transaction changing status: wallet credit/refund, the order it pays for, notifications.
    private void ApplyTransactionStatus(SqliteConnection conn, SqliteTransaction tx, Transaction e, TxStatus status, string via, string? note)
    {
        var id = e.Id;
        var becomingApproved = e.Status != TxStatus.Approved && status == TxStatus.Approved;
        var becomingRejected = e.Status != TxStatus.Rejected && status == TxStatus.Rejected;

        if (e.Type == TxTypes.WalletTopUp && e.Amount > 0 && e.UserId > 0)
        {
            var wasApproved = e.Status == TxStatus.Approved;
            var willBeApproved = status == TxStatus.Approved;
            if (wasApproved != willBeApproved)
            {
                var owner = LoadUser(conn, tx, e.UserId);
                if (owner is not null) { owner.Wallet = Math.Max(0, owner.Wallet + (willBeApproved ? e.Amount : -e.Amount)); UpsertUser(conn, tx, owner); }
            }
        }

        if (e.Type == TxTypes.Withdraw && e.Amount < 0 && e.UserId > 0)
        {
            var wasRefunded = e.Status == TxStatus.Rejected;
            var willBeRefunded = status == TxStatus.Rejected;
            if (wasRefunded != willBeRefunded)
            {
                var owner = LoadUser(conn, tx, e.UserId);
                if (owner is not null) { owner.Wallet = Math.Max(0, owner.Wallet + (willBeRefunded ? -e.Amount : e.Amount)); UpsertUser(conn, tx, owner); }
            }
        }

        if (e.Type == TxTypes.OrderPayment && !string.IsNullOrWhiteSpace(e.OrderCode) && e.Status != TxStatus.Approved && status == TxStatus.Approved)
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Code=@code", new { code = e.OrderCode }, tx);
            if (oj is not null)
            {
                var ord = Deserialize<Order>(oj)!;
                if (ord.Status == OrderStatus.PendingApproval)
                {
                    ord.Status = OrderStatus.Preparing;
                    AppendOrderHistory(ord, OrderStatus.PendingApproval, OrderStatus.Preparing, "سیستم (تأیید پرداخت)", "تأیید پرداخت سفارش");
                    UpsertOrder(conn, tx, ord);
                    RefreshUserStats(conn, tx, ord.UserId);
                }
            }
        }

        // A rejected order payment cancels the still-pending order, so the site status mirrors the receipt
        // decision. Routed through the same cancel logic the panel uses, which restores the stock and
        // refunds ONLY what was actually collected — for a pending order that is the wallet portion. The
        // rejected receipt's money never arrived, so it is never credited. No penalty: the customer didn't
        // cancel, we rejected.
        if (e.Type == TxTypes.OrderPayment && !string.IsNullOrWhiteSpace(e.OrderCode) && e.Status != TxStatus.Rejected && status == TxStatus.Rejected)
        {
            var orderId = conn.QueryFirstOrDefault<int?>("SELECT Id FROM Orders WHERE Code=@code", new { code = e.OrderCode }, tx);
            if (orderId is int oid)
                CancelOrderInTx(conn, tx, oid, "سیستم (رد پرداخت)",
                    note is { Length: > 0 } ? note : "رد پرداخت سفارش", applyPenalty: false, settlePayment: false);
        }

        e.Status = status; e.ApprovedVia = via; if (note is not null) e.Note = note;
        var json = Serialize(e);
        conn.Execute("UPDATE Transactions SET Status=@s, DataJson=@d WHERE Id=@id", new { s = (int)e.Status, d = json, id }, tx);
        AppendOutbox(conn, tx, "Transactions", id, SyncOp.Upsert, json);

        if (becomingApproved && e.UserId > 0)
        {
            if (e.Type == TxTypes.WalletTopUp)
                AddNotificationTx(conn, tx, e.UserId, "شارژ کیف پول", $"کیف پول شما به مبلغ {e.Amount:N0} تومان شارژ شد.", "/account/wallet");
            else if (e.Type == TxTypes.OrderPayment)
                AddNotificationTx(conn, tx, e.UserId, "پرداخت تأیید شد", "پرداخت سفارش شما تأیید و سفارش در حال آماده‌سازی است.", "/account/orders");
        }

        if (becomingRejected && e.UserId > 0 && e.Type == TxTypes.OrderPayment)
            AddNotificationTx(conn, tx, e.UserId, "پرداخت رد شد",
                note is { Length: > 0 } ? $"پرداخت سفارش شما رد شد: {note}" : "پرداخت سفارش شما رد شد.", "/account/orders");

        // A deposit that falls through deserves the same word as an order payment. It used to be rejected
        // only by a person, who would say why; the gateway now closes an unpaid one on its own, and a row
        // that quietly stops waiting with nothing said is how a customer decides the shop ate their money.
        if (becomingRejected && e.UserId > 0 && e.Type == TxTypes.WalletTopUp)
            AddNotificationTx(conn, tx, e.UserId, "واریز انجام نشد",
                note is { Length: > 0 } ? $"درخواست شارژ کیف پول شما لغو شد: {note}" : "درخواست شارژ کیف پول شما لغو شد.",
                "/account/wallet");
    }
}
