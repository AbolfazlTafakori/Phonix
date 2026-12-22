using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Phonix.Api.Models;
using Phonix.Api.Security;

namespace Phonix.Api.Data;

// Identity: bank cards and KYC review.
// Partial of SqliteDataStore -- split by domain the same way the JSON StoreData is (StoreOrders.cs etc.).
public sealed partial class SqliteDataStore
{
    // ── Bank cards ──────────────────────────────────────────────────────────────────────────────────────
    public IReadOnlyList<BankCard> GetAllCards(BankCardStatus? status = null)
    {
        var all = AllJson<BankCard>("Cards");
        if (status is BankCardStatus s) all = all.Where(c => c.Status == s).ToList();
        return all.OrderByDescending(c => c.Id).ToList();
    }
    public IReadOnlyList<BankCard> GetUserCards(int userId) =>
        AllJson<BankCard>("Cards").Where(c => c.UserId == userId).OrderByDescending(c => c.Id).ToList();
    public BankCard? GetCard(int id) => OneJson<BankCard>("Cards", id);

    public AddCardResult AddCard(int userId, string cardNumber, string holderName, string cardImage) =>
        WriteTx<AddCardResult>((conn, tx) =>
        {
            var user = LoadUser(conn, tx, userId);
            if (user is null) return new AddCardResult(null, "کاربر یافت نشد.");
            if (CheckCardInput(conn, tx, userId, cardNumber, holderName, cardImage, null) is var (digits, name, error) && error is not null)
                return new AddCardResult(null, error);

            var card = new BankCard
            {
                UserId = userId, UserName = string.IsNullOrWhiteSpace(user.Name) ? user.Username : user.Name,
                CardNumber = digits, HolderName = name, CardImage = cardImage.Trim(), Bank = BankFromCard(digits),
                Status = BankCardStatus.Pending, Date = Today(),
            };
            var id = (int)conn.ExecuteScalar<long>(
                "INSERT INTO Cards (UserId, Status, DataJson) VALUES (@UserId,@Status,@DataJson); SELECT last_insert_rowid();",
                new { card.UserId, Status = (int)card.Status, DataJson = Serialize(card) }, tx);
            card.Id = id;
            var json = Serialize(card);
            conn.Execute("UPDATE Cards SET DataJson=@d WHERE Id=@id", new { d = json, id }, tx);
            AppendOutbox(conn, tx, "Cards", id, SyncOp.Upsert, json);
            return new AddCardResult(card, null);
        });

    // A card turned down is corrected in place instead of being registered again: the user fixes whatever
    // support asked for — most often the photo — and the same record goes back for review. ONLY while it is
    // rejected. An approved card is the evidence behind the owner's level 1, and a pending one is already in
    // front of staff and may be sitting in the receipt bot's chat; editing either underneath them would mean
    // a decision taken on something other than what was reviewed.
    public AddCardResult UpdateCard(int userId, int cardId, string cardNumber, string holderName, string cardImage) =>
        WriteTx<AddCardResult>((conn, tx) =>
        {
            var row = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Cards WHERE Id=@id", new { id = cardId }, tx);
            if (row is null) return new AddCardResult(null, "کارت یافت نشد.");
            var card = Deserialize<BankCard>(row)!;
            if (card.UserId != userId) return new AddCardResult(null, "این کارت متعلق به شما نیست.");
            if (card.Status != BankCardStatus.Rejected)
                return new AddCardResult(null, "فقط کارتی که رد شده قابل ویرایش است.");
            if (CheckCardInput(conn, tx, userId, cardNumber, holderName, cardImage, cardId) is var (digits, name, error) && error is not null)
                return new AddCardResult(null, error);

            card.CardNumber = digits; card.HolderName = name; card.CardImage = cardImage.Trim();
            card.Bank = BankFromCard(digits);
            // Back to square one for review, and the old rejection goes with it: the note, and the decision
            // trail the panel and the bot read to tell an already-settled card from a fresh one.
            card.Status = BankCardStatus.Pending;
            card.Note = null; card.RejectionReason = null;
            card.DecidedVia = null; card.DecidedBy = null; card.DecidedAtUtc = null;
            card.TelegramChatId = null; card.TelegramMessageId = null;
            card.Date = Today();
            var json = Serialize(card);
            conn.Execute("UPDATE Cards SET Status=@s, DataJson=@d WHERE Id=@id", new { s = (int)card.Status, d = json, id = cardId }, tx);
            AppendOutbox(conn, tx, "Cards", cardId, SyncOp.Upsert, json);
            return new AddCardResult(card, null);
        });

    // Shared by registering and correcting a card: the normalized number and name, or the first thing wrong
    // with them. skipCardId leaves a card out of the duplicate check, so correcting one does not collide with
    // itself.
    private (string Digits, string Name, string? Error) CheckCardInput(
        SqliteConnection conn, SqliteTransaction tx, int userId, string cardNumber, string holderName, string cardImage, int? skipCardId)
    {
        var digits = InputValidation.DigitsOnly(cardNumber);
        if (digits.Length != 16) return ("", "", "شماره کارت باید ۱۶ رقم باشد.");
        if (!InputValidation.PassesLuhn(digits)) return ("", "", "شماره کارت نامعتبر است.");
        var name = (holderName ?? "").Trim();
        if (name.Length == 0) return ("", "", "نام صاحب کارت را وارد کنید.");
        if (!InputValidation.IsPersianName(name)) return ("", "", "نام صاحب کارت باید فقط با حروف فارسی نوشته شود.");
        if (string.IsNullOrWhiteSpace(cardImage)) return ("", "", "تصویر کارت بانکی را بارگذاری کنید.");
        var dup = conn.Query("SELECT Id, DataJson FROM Cards WHERE UserId=@userId", new { userId }, tx)
            .Any(r => (int)(long)r.Id != skipCardId && Deserialize<BankCard>((string)r.DataJson)!.CardNumber == digits);
        if (dup) return ("", "", "این کارت قبلاً ثبت شده است.");
        return (digits, name, null);
    }

    public BankCard? SetCardStatus(int id, BankCardStatus status, string? note) =>
        WriteTx<BankCard?>((conn, tx) =>
        {
            var cj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Cards WHERE Id=@id", new { id }, tx);
            if (cj is null) return null;
            var card = Deserialize<BankCard>(cj)!;
            ApplyCardStatus(conn, tx, card, status, note);
            return card;
        });

    // A staff decision (panel or receipt bot): only a Pending card, checked in the same write — see DecideTransaction.
    public Decision<BankCard> DecideCard(int id, BankCardStatus status, string? note, string via, string? by) =>
        WriteTx((conn, tx) =>
        {
            var cj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Cards WHERE Id=@id", new { id }, tx);
            if (cj is null) return new Decision<BankCard>(null, false);
            var card = Deserialize<BankCard>(cj)!;
            if (card.Status != BankCardStatus.Pending) return new Decision<BankCard>(card, false);
            card.DecidedVia = via;
            card.DecidedBy = string.IsNullOrWhiteSpace(by) ? null : by.Trim();
            card.DecidedAtUtc = DateTime.UtcNow;
            ApplyCardStatus(conn, tx, card, status, note);
            return new Decision<BankCard>(card, true);
        });

    private void ApplyCardStatus(SqliteConnection conn, SqliteTransaction tx, BankCard card, BankCardStatus status, string? note)
    {
        var id = card.Id;
        card.Status = status; card.Note = note;
        card.RejectionReason = status == BankCardStatus.Rejected ? note : null;
        if (status == BankCardStatus.Approved)
        {
            var owner = LoadUser(conn, tx, card.UserId);
            if (owner is not null && owner.VerificationLevel < 1)
            {
                owner.VerificationLevel = 1;
                UpsertUser(conn, tx, owner);
                AddNotificationTx(conn, tx, owner.Id, "احراز هویت سطح ۱ تأیید شد",
                    "تبریک! احراز هویت سطح یک شما با موفقیت انجام شد و کارت بانکی شما تأیید گردید. اکنون می‌توانید خرید کنید.", "/account/kyc");
            }
        }
        var json = Serialize(card);
        conn.Execute("UPDATE Cards SET Status=@s, DataJson=@d WHERE Id=@id", new { s = (int)card.Status, d = json, id }, tx);
        AppendOutbox(conn, tx, "Cards", id, SyncOp.Upsert, json);
    }

    public bool DeleteCard(int id) => DeleteRow("Cards", id);

    private static string BankFromCard(string digits)
    {
        if (digits.Length < 6) return "";
        return digits[..6] switch
        {
            "603799" => "ملی ایران", "589210" => "سپه", "627648" or "207177" => "توسعه صادرات",
            "627961" => "صنعت و معدن", "603770" => "کشاورزی", "628023" => "مسکن", "627760" => "پست بانک",
            "502908" => "توسعه تعاون", "627412" => "اقتصاد نوین", "622106" or "627884" or "639194" => "پارسیان",
            "502229" or "639347" => "پاسارگاد", "627488" or "502910" => "کارآفرین", "621986" => "سامان",
            "639346" => "سینا", "502938" => "دی", "603769" => "صادرات", "610433" or "991975" => "ملت",
            "627353" or "585983" => "تجارت", "589463" => "رفاه", "502806" or "504172" => "شهر",
            "636214" => "آینده", "505785" => "ایران زمین", "636949" => "حکمت ایرانیان", "505416" => "گردشگری",
            "606373" => "قرض‌الحسنه مهر ایران", "628157" => "موسسه اعتباری توسعه", "606256" => "موسسه اعتباری ملل",
            _ => "",
        };
    }


    // ── KYC ─────────────────────────────────────────────────────────────────────────────────────────────
    public IReadOnlyList<KycRequest> GetAllKyc(KycStatus? status = null)
    {
        var all = AllJson<KycRequest>("Kyc").AsEnumerable();
        if (status is KycStatus s) all = all.Where(k => k.Status == s);
        return all.OrderByDescending(k => k.Id).ToList();
    }
    public KycRequest? GetKycForUser(int userId) =>
        AllJson<KycRequest>("Kyc").Where(k => k.UserId == userId).OrderByDescending(k => k.Id).FirstOrDefault();

    public KycRequest SubmitKyc(KycRequest input) =>
        WriteTx((conn, tx) =>
        {
            var existingRow = conn.Query("SELECT Id, DataJson FROM Kyc", transaction: tx)
                .FirstOrDefault(r => Deserialize<KycRequest>((string)r.DataJson)!.UserId == input.UserId);
            if (existingRow is null)
            {
                input.Status = KycStatus.Pending; input.Note = null;
                if (string.IsNullOrWhiteSpace(input.Date)) input.Date = Today();
                var id = (int)conn.ExecuteScalar<long>("INSERT INTO Kyc (DataJson) VALUES (@d); SELECT last_insert_rowid();", new { d = Serialize(input) }, tx);
                input.Id = id;
                var newJson = Serialize(input);
                conn.Execute("UPDATE Kyc SET DataJson=@d WHERE Id=@id", new { d = newJson, id }, tx);
                AppendOutbox(conn, tx, "Kyc", id, SyncOp.Upsert, newJson);
                return input;
            }
            var existing = Deserialize<KycRequest>((string)existingRow.DataJson)!;
            existing.FullName = input.FullName; existing.NationalId = input.NationalId; existing.BirthDate = input.BirthDate;
            existing.CardImage = input.CardImage; existing.SelfieImage = input.SelfieImage;
            existing.Status = KycStatus.Pending; existing.Note = null; existing.Date = Today();
            var existingJson = Serialize(existing);
            conn.Execute("UPDATE Kyc SET DataJson=@d WHERE Id=@id", new { d = existingJson, id = existing.Id }, tx);
            AppendOutbox(conn, tx, "Kyc", existing.Id, SyncOp.Upsert, existingJson);
            return existing;
        });

    public KycRequest? SetKycStatus(int id, KycStatus status, string? note) =>
        WriteTx<KycRequest?>((conn, tx) =>
        {
            var kj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Kyc WHERE Id=@id", new { id }, tx);
            if (kj is null) return null;
            var req = Deserialize<KycRequest>(kj)!;
            ApplyKycStatus(conn, tx, req, status, note);
            return req;
        });

    // A staff decision (panel or receipt bot): only a Pending request, checked in the same write — see DecideTransaction.
    public Decision<KycRequest> DecideKyc(int id, KycStatus status, string? note, string via, string? by) =>
        WriteTx((conn, tx) =>
        {
            var kj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Kyc WHERE Id=@id", new { id }, tx);
            if (kj is null) return new Decision<KycRequest>(null, false);
            var req = Deserialize<KycRequest>(kj)!;
            if (req.Status != KycStatus.Pending) return new Decision<KycRequest>(req, false);
            req.DecidedVia = via;
            req.DecidedBy = string.IsNullOrWhiteSpace(by) ? null : by.Trim();
            req.DecidedAtUtc = DateTime.UtcNow;
            ApplyKycStatus(conn, tx, req, status, note);
            return new Decision<KycRequest>(req, true);
        });

    // Corrects a decision that has already been applied, in either direction: an identity approved by
    // mistake, or one rejected by mistake. DecideKyc deliberately refuses anything but a Pending request, so
    // the panel and the receipt bot can never both settle the same review — but that also left every decided
    // request frozen, and the panel kept showing buttons the server would only answer with a conflict. This
    // is the deliberate second step: it applies ONLY to a request that is already decided, so the race
    // DecideKyc guards is untouched.
    public Decision<KycRequest> OverrideKyc(int id, KycStatus status, string? note, string via, string? by) =>
        WriteTx((conn, tx) =>
        {
            var kj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Kyc WHERE Id=@id", new { id }, tx);
            if (kj is null) return new Decision<KycRequest>(null, false);
            var req = Deserialize<KycRequest>(kj)!;
            // Nothing to correct: still awaiting a first decision, or already in the state being asked for.
            if (req.Status == KycStatus.Pending || req.Status == status) return new Decision<KycRequest>(req, false);
            req.DecidedVia = via;
            req.DecidedBy = string.IsNullOrWhiteSpace(by) ? null : by.Trim();
            req.DecidedAtUtc = DateTime.UtcNow;
            // Approving raises the user to level 2 inside ApplyKycStatus; only the way down needs undoing here.
            ApplyKycStatus(conn, tx, req, status, note);
            if (status != KycStatus.Approved) DropLevelTwo(conn, tx, req.UserId);
            return new Decision<KycRequest>(req, true);
        });

    // Removes the record outright, so the user starts a level-2 submission from scratch rather than editing a
    // rejected one. An approved record takes the tier down with it: deleting the evidence while leaving the
    // user at level 2 would be worse than the approval it was meant to undo.
    public bool DeleteKyc(int id) =>
        WriteTx((conn, tx) =>
        {
            var kj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Kyc WHERE Id=@id", new { id }, tx);
            if (kj is null) return false;
            var req = Deserialize<KycRequest>(kj)!;
            if (req.Status == KycStatus.Approved) DropLevelTwo(conn, tx, req.UserId);
            conn.Execute("DELETE FROM Kyc WHERE Id=@id", new { id }, tx);
            AppendOutbox(conn, tx, "Kyc", id, SyncOp.Delete, null);
            return true;
        });

    // Takes a user off level 2 once their KYC no longer backs it. Level 1 is an approved bank card, so the
    // tier is rederived from the cards the user actually holds instead of assuming 1. Verified is cleared in
    // the same write, which is also what keeps HealVerificationLevels from restoring level 2 on next start.
    private void DropLevelTwo(SqliteConnection conn, SqliteTransaction tx, int userId)
    {
        var user = LoadUser(conn, tx, userId);
        if (user is null || user.VerificationLevel < 2) return;
        var hasApprovedCard = conn.Query<string>("SELECT DataJson FROM Cards", transaction: tx)
            .Select(j => Deserialize<BankCard>(j)!)
            .Any(c => c.UserId == userId && c.Status == BankCardStatus.Approved);
        user.VerificationLevel = hasApprovedCard ? 1 : 0;
        user.Verified = false;
        UpsertUser(conn, tx, user);
    }

    private void ApplyKycStatus(SqliteConnection conn, SqliteTransaction tx, KycRequest req, KycStatus status, string? note)
    {
        var id = req.Id;
        req.Status = status; req.Note = note;
        req.RejectionReason = status == KycStatus.Rejected ? note : null;
        if (status == KycStatus.Approved)
        {
            var user = LoadUser(conn, tx, req.UserId);
            if (user is not null) { user.VerificationLevel = 2; user.Verified = true; UpsertUser(conn, tx, user); }
        }
        var json = Serialize(req);
        conn.Execute("UPDATE Kyc SET DataJson=@d WHERE Id=@id", new { d = json, id }, tx);
        AppendOutbox(conn, tx, "Kyc", id, SyncOp.Upsert, json);
    }
}
