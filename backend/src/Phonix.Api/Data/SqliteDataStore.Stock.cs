using Dapper;
using Microsoft.Data.Sqlite;
using Phonix.Api.Models;
using Phonix.Api.Services;

namespace Phonix.Api.Data;

// Stock pool: the virtual inventory of ready-to-deliver items. Same hybrid shape as the rest of the store
// (indexed ProductId/Status columns + the full object in DataJson). The pull path runs inside WriteTx so two
// concurrent orders can never reserve the same item — the IMMEDIATE transaction serializes them exactly like
// wallet debits and stock decrements.
public sealed partial class SqliteDataStore
{
    private void UpsertStockItem(SqliteConnection conn, SqliteTransaction? tx, StockItem s)
    {
        var json = Serialize(s);
        conn.Execute("UPDATE StockItems SET ProductId=@ProductId, Status=@Status, DataJson=@DataJson WHERE Id=@Id",
            new { s.Id, s.ProductId, Status = (int)s.Status, DataJson = json }, tx);
        if (tx is not null) AppendOutbox(conn, tx, "StockItems", s.Id, SyncOp.Upsert, json);
    }

    public IReadOnlyList<StockItem> GetStockItems(int? productId = null)
    {
        using var conn = OpenConnection();
        var sql = "SELECT DataJson FROM StockItems" + (productId is null ? "" : " WHERE ProductId = @productId") + " ORDER BY Id";
        return conn.Query<string>(sql, new { productId }).Select(j => Deserialize<StockItem>(j)!).ToList();
    }

    public StockItem? GetStockItem(int id) => OneJson<StockItem>("StockItems", id);

    public List<StockItem> AddStockItems(int productId, IEnumerable<string> contents, string? addedBy) =>
        WriteTx((conn, tx) =>
        {
            var added = new List<StockItem>();
            foreach (var content in contents)
            {
                var item = new StockItem { ProductId = productId, Content = content, AddedBy = addedBy };
                var id = (int)conn.ExecuteScalar<long>(@"
INSERT INTO StockItems (ProductId, Status, DataJson) VALUES (@ProductId, @Status, @DataJson);
SELECT last_insert_rowid();",
                    new { item.ProductId, Status = (int)item.Status, DataJson = Serialize(item) }, tx);
                item.Id = id;
                UpsertStockItem(conn, tx, item);
                added.Add(item);
            }
            return added;
        });

    public bool SetStockItemStatus(int id, StockItemStatus status) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockItems WHERE Id = @id", new { id }, tx);
            if (json is null) return false;
            var item = Deserialize<StockItem>(json)!;
            var allowed = (item.Status, status) switch
            {
                (StockItemStatus.Available, StockItemStatus.Disabled) => true,
                (StockItemStatus.Disabled, StockItemStatus.Available) => true,
                (StockItemStatus.Reserved, StockItemStatus.Available) => true, // release an abandoned pull
                _ => false,
            };
            if (!allowed) return false;
            item.Status = status;
            if (status == StockItemStatus.Available) { item.OrderId = null; item.UnitId = null; }
            UpsertStockItem(conn, tx, item);
            return true;
        });

    public bool DeleteStockItem(int id) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockItems WHERE Id = @id", new { id }, tx);
            if (json is null) return false;
            if (Deserialize<StockItem>(json)!.Status == StockItemStatus.Delivered) return false;
            var deleted = conn.Execute("DELETE FROM StockItems WHERE Id = @id", new { id }, tx) > 0;
            if (deleted) AppendOutbox(conn, tx, "StockItems", id, SyncOp.Delete, null);
            return deleted;
        });

    public StockItem? PullStockItem(int productId, int orderId, int unitId) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>(
                "SELECT DataJson FROM StockItems WHERE ProductId = @productId AND Status = @status ORDER BY Id LIMIT 1",
                new { productId, status = (int)StockItemStatus.Available }, tx);
            if (json is null) return null;
            var item = Deserialize<StockItem>(json)!;
            item.Status = StockItemStatus.Reserved;
            item.OrderId = orderId;
            item.UnitId = unitId;
            UpsertStockItem(conn, tx, item);
            return item;
        });

    // ── Multi-seat stock accounts (slots embedded in DataJson, like Order.Units) ───────────────────
    // Every mutation runs inside WriteTx (IMMEDIATE), so two concurrent orders can never reserve the same
    // consecutive run — the same guarantee the one-shot item pool gets.

    private void UpsertStockAccount(SqliteConnection conn, SqliteTransaction? tx, StockAccount a)
    {
        var json = Serialize(a);
        conn.Execute("UPDATE StockAccounts SET ProductId=@ProductId, DataJson=@DataJson WHERE Id=@Id",
            new { a.Id, a.ProductId, DataJson = json }, tx);
        if (tx is not null) AppendOutbox(conn, tx, "StockAccounts", a.Id, SyncOp.Upsert, json);
    }

    public IReadOnlyList<StockAccount> GetStockAccounts(int? productId = null)
    {
        using var conn = OpenConnection();
        var sql = "SELECT DataJson FROM StockAccounts" + (productId is null ? "" : " WHERE ProductId = @productId") + " ORDER BY Id";
        return conn.Query<string>(sql, new { productId }).Select(j => Deserialize<StockAccount>(j)!).ToList();
    }

    public StockAccount? GetStockAccount(int id) => OneJson<StockAccount>("StockAccounts", id);

    public StockAccount AddStockAccount(StockAccount account) =>
        WriteTx((conn, tx) =>
        {
            account.Slots = StockAccount.GenerateSlots(account.Capacity);
            var id = (int)conn.ExecuteScalar<long>(@"
INSERT INTO StockAccounts (ProductId, DataJson) VALUES (@ProductId, @DataJson);
SELECT last_insert_rowid();",
                new { account.ProductId, DataJson = Serialize(account) }, tx);
            account.Id = id;
            UpsertStockAccount(conn, tx, account);
            return account;
        });

    // One-time normalization: re-encrypts any StockAccount password still stored as plaintext (accounts saved
    // before at-rest encryption was mandatory) under the current key. Idempotent — an already-encrypted
    // password (FieldCrypto or the old optional BackupCrypto scheme) is left untouched, so restarts are no-ops.
    public int MigratePlaintextStockPasswords() =>
        WriteTx((conn, tx) =>
        {
            var rows = conn.Query<(long Id, string DataJson)>("SELECT Id, DataJson FROM StockAccounts", transaction: tx).ToList();
            var migrated = 0;
            foreach (var row in rows)
            {
                var acc = Deserialize<StockAccount>(row.DataJson)!;
                if (string.IsNullOrEmpty(acc.Password)
                    || FieldCrypto.LooksEncrypted(acc.Password) || BackupCrypto.LooksEncrypted(acc.Password))
                    continue;
                acc.Password = SensitiveField.Protect(acc.Password);
                var json = Serialize(acc);
                conn.Execute("UPDATE StockAccounts SET DataJson = @d WHERE Id = @id", new { d = json, id = row.Id }, tx);
                AppendOutbox(conn, tx, "StockAccounts", row.Id, SyncOp.Upsert, json);
                migrated++;
            }
            return migrated;
        });

    public StockAccount? UpdateStockAccount(int id, string username, string? encryptedPassword, string plan,
        string planType, int capacity, int months) =>
        WriteTx<StockAccount?>((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockAccounts WHERE Id = @id", new { id }, tx);
            if (json is null) return null;
            var acc = Deserialize<StockAccount>(json)!;
            if (!StockRules.ApplyAccountEdit(acc, username, encryptedPassword, plan, planType, capacity, months)) return null;
            UpsertStockAccount(conn, tx, acc);
            return acc;
        });

    public bool DeleteStockAccount(int id, bool force = false) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockAccounts WHERE Id = @id", new { id }, tx);
            if (json is null) return false;
            if (!force && Deserialize<StockAccount>(json)!.Slots.Any(s => s.Status == StockItemStatus.Delivered)) return false;
            var deleted = conn.Execute("DELETE FROM StockAccounts WHERE Id = @id", new { id }, tx) > 0;
            if (deleted) AppendOutbox(conn, tx, "StockAccounts", id, SyncOp.Delete, null);
            return deleted;
        });

    public bool SetStockAccountDisabled(int id, bool disabled) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockAccounts WHERE Id = @id", new { id }, tx);
            if (json is null) return false;
            var acc = Deserialize<StockAccount>(json)!;
            acc.Disabled = disabled;
            UpsertStockAccount(conn, tx, acc);
            return true;
        });

    public bool SetStockSlotStatus(int accountId, int slotId, StockItemStatus status) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockAccounts WHERE Id = @accountId", new { accountId }, tx);
            if (json is null) return false;
            var acc = Deserialize<StockAccount>(json)!;
            var slot = acc.Slots.FirstOrDefault(s => s.Id == slotId);
            if (slot is null || !StockRules.SlotTransitionAllowed(slot.Status, status)) return false;
            slot.Status = status;
            if (status == StockItemStatus.Available) { slot.OrderId = null; slot.UnitId = null; }
            UpsertStockAccount(conn, tx, acc);
            return true;
        });

    public (StockAccount Account, List<StockSlot> Slots)? ReserveStockSlots(int productId, int count, string planType, int orderId, int unitId)
    {
        if (count <= 0) return null;
        return WriteTx<(StockAccount, List<StockSlot>)?>((conn, tx) =>
        {
            var rows = conn.Query<string>(
                "SELECT DataJson FROM StockAccounts WHERE ProductId = @productId ORDER BY Id", new { productId }, tx);
            foreach (var acc in rows.Select(j => Deserialize<StockAccount>(j)!)
                         .Where(a => !a.Disabled && StockRules.AccountServesPlanType(a, planType)))
            {
                var run = StockRules.FindConsecutiveAvailable(acc, count);
                if (run is null) continue; // this account can't seat the whole request — try the next one
                foreach (var slot in run)
                {
                    slot.Status = StockItemStatus.Reserved;
                    slot.OrderId = orderId;
                    slot.UnitId = unitId;
                }
                UpsertStockAccount(conn, tx, acc);
                return (acc, run);
            }
            return null;
        });
    }

    public SeatReservation ReserveSeatsAcrossAccounts(int productId, int months, string planType, int count, int orderId, int unitId)
    {
        if (count <= 0) return new SeatReservation(Array.Empty<SeatGroup>(), 0, true);
        return WriteTx((conn, tx) =>
        {
            var accounts = conn.Query<string>(
                    "SELECT DataJson FROM StockAccounts WHERE ProductId = @productId ORDER BY Id", new { productId }, tx)
                .Select(j => Deserialize<StockAccount>(j)!)
                .Where(a => !a.Disabled && StockRules.AccountServesPlanType(a, planType) && StockRules.AccountServesMonths(a, months))
                .ToList();
            var reservation = StockRules.PlanSeatReservation(accounts, count, orderId, unitId, out var modified);
            foreach (var acc in accounts.Where(a => modified.Contains(a.Id)))
                UpsertStockAccount(conn, tx, acc);
            return reservation;
        });
    }

    public bool MarkStockSlotsDelivered(int orderId, int unitId) =>
        WriteTx((conn, tx) => UpdateReservedSlots(conn, tx, orderId, unitId, slot =>
        {
            slot.Status = StockItemStatus.Delivered;
            slot.DeliveredAtUtc = DateTime.UtcNow;
        }));

    // Takes seats back from the customer who holds them and puts them up for sale again. Every other path
    // out of Delivered is deliberately closed (see StockRules.SlotTransitionAllowed) because a seat handed
    // over is not something to free by accident or by tapping through a cycle of statuses — but a shared
    // subscription outlives its buyers, and until now the only way to reuse a finished one was to leave the
    // capacity dead or delete the whole account. The reason travels with it: the unit keeps it, and the
    // caller has what it needs to tell the customer.
    public IReadOnlyList<FreedSeats> FreeDeliveredSlots(int accountId, IReadOnlyList<int> slotIds, string reason, string? by) =>
        WriteTx<IReadOnlyList<FreedSeats>>((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM StockAccounts WHERE Id = @accountId", new { accountId }, tx);
            if (json is null) return Array.Empty<FreedSeats>();
            var acc = Deserialize<StockAccount>(json)!;

            // (order, unit) → the seats of theirs being freed here.
            var taken = new Dictionary<(int OrderId, int UnitId), List<string>>();
            var changed = false;
            foreach (var slotId in slotIds.Distinct())
            {
                var slot = acc.Slots.FirstOrDefault(s => s.Id == slotId);
                if (slot is null) continue;
                if (slot.Status is not (StockItemStatus.Delivered or StockItemStatus.Reserved)) continue;
                if (slot.OrderId is int oid && slot.UnitId is int uid)
                {
                    if (!taken.TryGetValue((oid, uid), out var labels)) taken[(oid, uid)] = labels = new List<string>();
                    labels.Add(slot.Label);
                }
                slot.Status = StockItemStatus.Available;
                slot.OrderId = null;
                slot.UnitId = null;
                slot.DeliveredAtUtc = null;
                changed = true;
            }
            if (!changed) return Array.Empty<FreedSeats>();   // nothing held was named: no write, no sync entry
            UpsertStockAccount(conn, tx, acc);

            // A unit's seats can be spread over several accounts (multi-inventory fulfilment), so it is only
            // over once nothing anywhere is still held for it — otherwise the customer keeps part of what
            // they bought and must not be told their account ended.
            var stillHeld = new HashSet<(int, int)>();
            foreach (var otherJson in conn.Query<string>("SELECT DataJson FROM StockAccounts", transaction: tx).ToList())
                foreach (var slot in Deserialize<StockAccount>(otherJson)!.Slots)
                    if (slot.OrderId is int oid && slot.UnitId is int uid
                        && slot.Status is StockItemStatus.Delivered or StockItemStatus.Reserved)
                        stillHeld.Add((oid, uid));

            var freed = new List<FreedSeats>();
            var stamp = DateTime.UtcNow;
            foreach (var ((orderId, unitId), labels) in taken)
            {
                var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Orders WHERE Id = @orderId", new { orderId }, tx);
                if (oj is null) continue;
                var order = Deserialize<Order>(oj)!;
                if (order.Units.FirstOrDefault(u => u.Id == unitId) is not { } unit) continue;
                var ended = !stillHeld.Contains((orderId, unitId));
                if (ended)
                {
                    unit.EndedAtUtc = stamp;
                    unit.EndedReason = reason;
                    unit.HandledBy = string.IsNullOrWhiteSpace(by) ? unit.HandledBy : by.Trim();
                    UpsertOrder(conn, tx, order);
                }
                freed.Add(new FreedSeats(order.Id, order.Code, order.UserId, unitId, unit.Name,
                    labels.OrderBy(l => l, StringComparer.Ordinal).ToList(), ended));
            }
            return freed;
        });

    public bool ReleaseStockSlots(int orderId, int unitId) =>
        WriteTx((conn, tx) => UpdateReservedSlots(conn, tx, orderId, unitId, slot =>
        {
            slot.Status = StockItemStatus.Available;
            slot.OrderId = null;
            slot.UnitId = null;
        }));

    private bool UpdateReservedSlots(SqliteConnection conn, SqliteTransaction? tx, int orderId, int unitId,
        Action<StockSlot> apply)
    {
        var changed = false;
        foreach (var json in conn.Query<string>("SELECT DataJson FROM StockAccounts", transaction: tx).ToList())
        {
            var acc = Deserialize<StockAccount>(json)!;
            var mine = acc.Slots.Where(s =>
                s.Status == StockItemStatus.Reserved && s.OrderId == orderId && s.UnitId == unitId).ToList();
            if (mine.Count == 0) continue;
            foreach (var slot in mine) apply(slot);
            UpsertStockAccount(conn, tx, acc);
            changed = true;
        }
        return changed;
    }

    public bool MarkStockItemDelivered(int orderId, int unitId) =>
        WriteTx((conn, tx) =>
        {
            var rows = conn.Query<string>("SELECT DataJson FROM StockItems WHERE Status = @status",
                new { status = (int)StockItemStatus.Reserved }, tx);
            var item = rows.Select(j => Deserialize<StockItem>(j)!)
                .FirstOrDefault(s => s.OrderId == orderId && s.UnitId == unitId);
            if (item is null) return false;
            item.Status = StockItemStatus.Delivered;
            item.DeliveredAtUtc = DateTime.UtcNow;
            UpsertStockItem(conn, tx, item);
            return true;
        });
}
