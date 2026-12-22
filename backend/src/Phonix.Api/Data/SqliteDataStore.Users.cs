using System.Globalization;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using Phonix.Api.Models;
using Phonix.Api.Security;

namespace Phonix.Api.Data;

// Users: CRUD, register/login lookups, rename/email, staff, auth, 2FA, one-time tokens.
// Partial of SqliteDataStore -- split by domain the same way the JSON StoreData is (StoreOrders.cs etc.).
public sealed partial class SqliteDataStore
{
    // ── Users (representative CRUD) ────────────────────────────────────────────────────────────────────

    // Writes the column projection + the full object payload in one statement. INSERT-or-UPDATE on the PK so
    // the same helper serves both new rows and edits.
    private void UpsertUser(SqliteConnection conn, SqliteTransaction? tx, AppUser u)
    {
        var json = Serialize(u);
        conn.Execute(@"
INSERT INTO Users (Id, Username, Email, Phone, Role, Blocked, ReferredBy, VerificationLevel, DataJson)
VALUES (@Id, @Username, @Email, @Phone, @Role, @Blocked, @ReferredBy, @VerificationLevel, @DataJson)
ON CONFLICT(Id) DO UPDATE SET
    Username=excluded.Username, Email=excluded.Email, Phone=excluded.Phone, Role=excluded.Role,
    Blocked=excluded.Blocked, ReferredBy=excluded.ReferredBy,
    VerificationLevel=excluded.VerificationLevel, DataJson=excluded.DataJson;",
            new
            {
                u.Id,
                u.Username,
                u.Email,
                u.Phone,
                Role = (int)u.Role,
                Blocked = u.Blocked ? 1 : 0,
                u.ReferredBy,
                u.VerificationLevel,
                DataJson = json,
            }, tx);
        if (tx is not null) AppendOutbox(conn, tx, "Users", u.Id, SyncOp.Upsert, json);
    }

    // Hot path (called on every authenticated request): O(log n) primary-key lookup, then deserialize.
    public AppUser? GetUser(int id)
    {
        using var conn = OpenConnection();
        var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Id = @id", new { id });
        return json is null ? null : Deserialize<AppUser>(json);
    }

    public AppUser? GetUserByUsername(string username)
    {
        using var conn = OpenConnection();
        var json = conn.QueryFirstOrDefault<string>(
            "SELECT DataJson FROM Users WHERE Username = @username COLLATE NOCASE", new { username });
        return json is null ? null : Deserialize<AppUser>(json);
    }

    public bool UsernameExists(string username)
    {
        using var conn = OpenConnection();
        return conn.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM Users WHERE Username = @username COLLATE NOCASE", new { username }) > 0;
    }

    public bool EmailExists(string email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        using var conn = OpenConnection();
        return conn.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM Users WHERE Email = @email COLLATE NOCASE", new { email }) > 0;
    }

    public AppUser? FindByLogin(string identifier)
    {
        // An empty identifier must match NOBODY. The query below compares against three columns that are
        // routinely blank — Phone always was, and Email can now be cleared by staff — so without this an
        // empty login box resolves to whichever account happens to have a blank field, handing an attacker a
        // named target to guess a password against instead of making them find a username first.
        if (string.IsNullOrWhiteSpace(identifier)) return null;
        using var conn = OpenConnection();
        // Username/Email are indexed; Phone is a cheap fallback scan (login only, and rate-limited).
        var json = conn.QueryFirstOrDefault<string>(@"
SELECT DataJson FROM Users
WHERE Username = @id COLLATE NOCASE OR Email = @id COLLATE NOCASE OR Phone = @id
LIMIT 1;", new { id = identifier });
        return json is null ? null : Deserialize<AppUser>(json);
    }

    public IReadOnlyList<AppUser> GetUsers(string? search = null, UserRole? role = null, bool? blocked = null)
    {
        using var conn = OpenConnection();
        // role/blocked are indexed-ish column filters pushed into SQL; the free-text search is applied after
        // materializing the filtered set. Username is searched along with Name/Email/Phone/Code — leaving it
        // out meant the one handle the panel shows an operator everywhere, and the one the ticket composer
        // asks them to type, was the one thing they could not look a customer up by.
        var sql = "SELECT DataJson FROM Users WHERE 1=1";
        if (role is not null) sql += " AND Role = @role";
        if (blocked is not null) sql += " AND Blocked = @blocked";
        sql += " ORDER BY Id DESC;";

        var rows = conn.Query<string>(sql, new { role = role is null ? 0 : (int)role.Value, blocked = blocked == true ? 1 : 0 });
        var users = rows.Select(j => Deserialize<AppUser>(j)!).ToList();

        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            users = users.Where(u =>
                u.Username.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                u.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                u.Email.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                u.Phone.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                u.Code.Contains(term, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return users;
    }

    // Signup that settles the "is this taken?" question inside the same write lock as the insert. Checking
    // first and inserting after leaves a window between the two: two requests carrying the same e-mail — a
    // double-tapped signup button is enough — both pass the check and both insert, and the account is then
    // reachable by an address that identifies two people, which breaks login-by-email and password reset.
    // Username has a unique index, so that pair raced into a constraint violation and a 500 instead of the
    // 409 the caller already knew how to render. WriteTx is BEGIN IMMEDIATE, so the second caller waits and
    // then sees the first one's row.
    public (AppUser? User, string? Error) TryRegisterUser(AppUser user)
    {
        PrepareNewUser(user);
        return WriteTx<(AppUser?, string?)>((conn, tx) =>
        {
            var username = user.Username ?? "";
            if (conn.ExecuteScalar<long>(
                    "SELECT COUNT(1) FROM Users WHERE Username = @username COLLATE NOCASE", new { username }, tx) > 0)
                return (null, "این نام کاربری قبلاً استفاده شده است.");

            var email = user.Email ?? "";
            if (!string.IsNullOrWhiteSpace(email) && conn.ExecuteScalar<long>(
                    "SELECT COUNT(1) FROM Users WHERE Email = @email COLLATE NOCASE", new { email }, tx) > 0)
                return (null, "این ایمیل قبلاً ثبت شده است.");

            return (InsertNewUser(conn, tx, user), null);
        });
    }

    public AppUser RegisterUser(AppUser user)
    {
        PrepareNewUser(user);
        return WriteTx((conn, tx) => InsertNewUser(conn, tx, user));
    }

    private static void PrepareNewUser(AppUser user)
    {
        user.Role = UserRole.Customer;
        user.SecurityStamp = SecurityStamp.New();
        // EmailVerified is left as the caller set it. It defaults to false, so an e-mail/password signup still
        // has to confirm before it can order; only a provider that has ALREADY proven the address (Google)
        // passes true. Forcing it false here also overrode that, which left every Google account unverified —
        // so the second Google sign-in met the "an unverified account already owns this e-mail" guard and sent
        // the user to password reset for an account that has no password.
        if (string.IsNullOrWhiteSpace(user.JoinedAt)) user.JoinedAt = Today();
    }

    private AppUser InsertNewUser(SqliteConnection conn, SqliteTransaction tx, AppUser user)
    {
        // Let SQLite assign the id (AUTOINCREMENT), then stamp the derived Code and rewrite the payload so
        // DataJson carries the final id+code. Both writes are in one transaction → atomic.
        var id = conn.ExecuteScalar<long>(@"
INSERT INTO Users (Username, Email, Phone, Role, Blocked, ReferredBy, VerificationLevel, DataJson)
VALUES (@Username, @Email, @Phone, @Role, @Blocked, @ReferredBy, @VerificationLevel, @DataJson);
SELECT last_insert_rowid();",
                new
                {
                    user.Username, user.Email, user.Phone, Role = (int)user.Role,
                    Blocked = user.Blocked ? 1 : 0, user.ReferredBy, user.VerificationLevel,
                    DataJson = Serialize(user),
                }, tx);

        user.Id = (int)id;
        user.Code = NextUserCode(conn, tx);
        var json = Serialize(user);
        conn.Execute("UPDATE Users SET DataJson = @DataJson WHERE Id = @Id",
            new { DataJson = json, user.Id }, tx);
        AppendOutbox(conn, tx, "Users", user.Id, SyncOp.Upsert, json);
        return user;
    }

    // Runs inside the caller's write transaction, so the uniqueness probe and the insert that uses the code
    // are covered by the same IMMEDIATE lock — two concurrent registrations can't pick the same code.
    private static string NextUserCode(SqliteConnection conn, SqliteTransaction tx) =>
        UserCodes.Next(code => conn.ExecuteScalar<long>(
            "SELECT COUNT(1) FROM Users WHERE json_extract(DataJson, '$.Code') = @code", new { code }, tx) > 0);

    // One-time normalization: rewrites legacy sequential "U-1007"-style codes to the random numeric format,
    // so the Telegram receipt and the panel show the same kind of id for every account, old or new.
    // Idempotent — already-numeric codes are untouched, so restarts are no-ops.
    public int MigrateLegacyUserCodes() =>
        WriteTx((conn, tx) =>
        {
            var rows = conn.Query<(long Id, string DataJson)>("SELECT Id, DataJson FROM Users", transaction: tx).ToList();
            var migrated = 0;
            foreach (var row in rows)
            {
                var user = Deserialize<AppUser>(row.DataJson)!;
                if (!string.IsNullOrWhiteSpace(user.Code) && user.Code.All(char.IsAsciiDigit)) continue;
                user.Code = NextUserCode(conn, tx);
                conn.Execute("UPDATE Users SET DataJson = @d WHERE Id = @id", new { d = Serialize(user), id = row.Id }, tx);
                migrated++;
            }
            return migrated;
        });

    // Read-modify-write under IMMEDIATE so two concurrent edits to the same user can't clobber each other.
    public bool UpdateUser(int id, Action<AppUser> mutate) =>
        WriteTx((conn, tx) =>
        {
            var json = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Id = @id", new { id }, tx);
            if (json is null) return false;
            var user = Deserialize<AppUser>(json)!;
            mutate(user);
            UpsertUser(conn, tx, user);
            return true;
        });

    public bool DeleteUser(int id) =>
        WriteTx((conn, tx) =>
        {
            var deleted = conn.Execute("DELETE FROM Users WHERE Id = @id", new { id }, tx) > 0;
            if (deleted) AppendOutbox(conn, tx, "Users", id, SyncOp.Delete, null);
            return deleted;
        });


    // ── Users: rename/email/owner ───────────────────────────────────────────────────────────────────────
    public string? SetUsername(int userId, string username) =>
        WriteTx<string?>((conn, tx) =>
        {
            var user = LoadUser(conn, tx, userId);
            if (user is null) return "کاربر یافت نشد.";
            var u = (username ?? "").Trim();
            if (string.Equals(u, user.Username, StringComparison.Ordinal)) return null;
            if (u.Length is < 3 or > 20) return "نام کاربری باید بین ۳ تا ۲۰ کاراکتر باشد.";
            if (!u.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
                return "نام کاربری فقط می‌تواند شامل حروف و اعداد انگلیسی باشد (بدون فاصله و خط تیره).";
            var taken = conn.ExecuteScalar<long>("SELECT COUNT(1) FROM Users WHERE Id <> @userId AND Username = @u COLLATE NOCASE", new { userId, u }, tx) > 0;
            if (taken) return "این نام کاربری قبلاً گرفته شده است.";
            // The owner is identified BY USERNAME, so the configured name is a privilege handle. Taking it
            // would inherit every owner-only section; the owner leaving it would free it for the next account
            // that asks. Both are refused here, on the one path every rename goes through.
            if (OwnerAccount.IsReservedUsername(u, user.Username))
                return "این نام کاربری در دسترس نیست.";
            if (OwnerAccount.IsOwner(user.Username))
                return "نام کاربری حساب مالک مجموعه قابل تغییر نیست.";
            user.Username = u;
            UpsertUser(conn, tx, user);
            return null;
        });

    public string? SetEmail(int userId, string email) =>
        WriteTx<string?>((conn, tx) =>
        {
            var user = LoadUser(conn, tx, userId);
            if (user is null) return "کاربر یافت نشد.";
            var mail = (email ?? "").Trim();
            if (string.Equals(mail, user.Email, StringComparison.OrdinalIgnoreCase)) return null;
            if (!string.IsNullOrWhiteSpace(mail) &&
                conn.ExecuteScalar<long>("SELECT COUNT(1) FROM Users WHERE Id <> @userId AND Email = @mail COLLATE NOCASE", new { userId, mail }, tx) > 0)
                return "این ایمیل قبلاً برای حساب دیگری ثبت شده است.";
            user.Email = mail;
            // A different address has never been proven: the verified flag must not survive the change,
            // otherwise the checkout's verified-email gate can be bypassed with an address nobody owns.
            user.EmailVerified = false;
            UpsertUser(conn, tx, user);
            return null;
        });

    // Claims one verification-email send for this account, or refuses and says when the next one is due.
    //
    // Per ACCOUNT, not per IP. The thing being protected is the customer's inbox and the shop's sending
    // reputation, and both belong to the account — an IP limit would let one person hammer a mailbox from a
    // phone and a laptop, while punishing everyone behind a shared office connection. (The per-IP ceiling in
    // Program.cs still applies underneath this.)
    //
    // A sliding window, not a fixed one: with a fixed hour boundary a user can send the whole allowance at
    // 10:59 and again at 11:01. Only the sends inside the last hour are kept, so `RetryAtUtc` is the exact
    // moment the oldest of them ages out. Done under the write lock, so two clicks in the same instant
    // cannot both find a free slot.
    public (bool Allowed, DateTime? RetryAtUtc) TryConsumeVerificationSend(int userId, int maxPerHour) =>
        WriteTx<(bool, DateTime?)>((conn, tx) =>
        {
            var user = LoadUser(conn, tx, userId);
            if (user is null) return (false, null);

            var now = DateTime.UtcNow;
            var window = TimeSpan.FromHours(1);
            var recent = (user.VerificationSendsUtc ?? new List<DateTime>())
                .Where(t => now - t < window)
                .OrderBy(t => t)
                .ToList();

            if (maxPerHour > 0 && recent.Count >= maxPerHour)
            {
                // Persist the pruning even on a refusal, so the list can't keep stale entries indefinitely.
                user.VerificationSendsUtc = recent;
                UpsertUser(conn, tx, user);
                return (false, recent[0] + window);
            }

            recent.Add(now);
            user.VerificationSendsUtc = recent;
            UpsertUser(conn, tx, user);
            return (true, null);
        });

    public void EnsureOwnerFromEnvironment()
    {
        var username = Environment.GetEnvironmentVariable("PHONIX_OWNER_USERNAME")?.Trim();
        var password = Environment.GetEnvironmentVariable("PHONIX_OWNER_PASSWORD");
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password)) return;

        WriteTx<object?>((conn, tx) =>
        {
            var oj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Username = @username COLLATE NOCASE", new { username }, tx);
            if (oj is null)
            {
                var owner = new AppUser
                {
                    // No Email here — the bootstrap only collects a username/password from env vars, so there
                    // is no address to have verified. EmailVerified must stay false (its default) until the
                    // owner actually adds and confirms one; force-setting it true here previously claimed a
                    // verification that never happened, for an address that didn't even exist.
                    Name = username, Username = username, Password = PasswordHasher.Hash(password), Role = UserRole.Admin,
                    SecurityStamp = SecurityStamp.New(), Verified = true, VerificationLevel = 2, JoinedAt = Today(),
                };
                var id = (int)conn.ExecuteScalar<long>(@"
INSERT INTO Users (Username, Email, Phone, Role, Blocked, ReferredBy, VerificationLevel, DataJson)
VALUES (@Username,@Email,@Phone,@Role,@Blocked,@ReferredBy,@VerificationLevel,@DataJson); SELECT last_insert_rowid();",
                    new { owner.Username, owner.Email, owner.Phone, Role = (int)owner.Role, Blocked = 0, owner.ReferredBy, owner.VerificationLevel, DataJson = Serialize(owner) }, tx);
                owner.Id = id; owner.Code = NextUserCode(conn, tx);
                var ownerJson = Serialize(owner);
                conn.Execute("UPDATE Users SET DataJson=@d WHERE Id=@id", new { d = ownerJson, id }, tx);
                AppendOutbox(conn, tx, "Users", id, SyncOp.Upsert, ownerJson);
            }
            else
            {
                var owner = Deserialize<AppUser>(oj)!;
                var changed = false;
                if (owner.Role != UserRole.Admin) { owner.Role = UserRole.Admin; changed = true; }
                if (owner.Blocked) { owner.Blocked = false; changed = true; }
                if (!PasswordHasher.Verify(password, owner.Password)) { owner.Password = PasswordHasher.Hash(password); owner.SecurityStamp = SecurityStamp.New(); changed = true; }
                // Repairs an owner created before the fix above: EmailVerified=true with no Email at all is
                // never a legitimate state, so any install that already booted with the old bootstrap gets
                // corrected here too, not just fresh installs going forward.
                if (string.IsNullOrWhiteSpace(owner.Email) && owner.EmailVerified) { owner.EmailVerified = false; changed = true; }
                if (changed) UpsertUser(conn, tx, owner);
            }
            return null;
        });
    }

    // ── Staff / auth / 2FA / tokens ─────────────────────────────────────────────────────────────────────

    public StaffResult PromoteToStaff(string username, UserRole role, IEnumerable<string> permissions) =>
        WriteTx<StaffResult>((conn, tx) =>
        {
            var u = (username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(u)) return new StaffResult(null, "نام کاربری را وارد کنید.");
            var uj = conn.QueryFirstOrDefault<string>("SELECT DataJson FROM Users WHERE Username = @u COLLATE NOCASE", new { u }, tx);
            var user = uj is null ? null : Deserialize<AppUser>(uj);
            if (user is null) return new StaffResult(null, "کاربری با این نام کاربری یافت نشد.");
            if (user.Role != UserRole.Customer) return new StaffResult(null, "این حساب از قبل دسترسی کارمندی دارد.");
            user.Role = role;
            user.Permissions = role == UserRole.Support ? permissions.Distinct().ToList() : new();
            user.SecurityStamp = SecurityStamp.New();
            UpsertUser(conn, tx, user);
            return new StaffResult(user, null);
        });

    public bool SetUserPermissions(int userId, IEnumerable<string> permissions) =>
        UpdateUser(userId, u => u.Permissions = permissions.Distinct().ToList());

    public string RotateSecurityStamp(int userId)
    {
        var stamp = SecurityStamp.New();
        var ok = UpdateUser(userId, u => u.SecurityStamp = stamp);
        return ok ? stamp : "";
    }

    public bool SetTwoFactorSecret(int userId, string secret) =>
        UpdateUser(userId, u => { u.TwoFactorSecret = secret; u.TwoFactorEnabled = false; });

    public bool SetTwoFactorEnabled(int userId, bool enabled) =>
        UpdateUser(userId, u => { u.TwoFactorEnabled = enabled; if (!enabled) u.TwoFactorSecret = ""; });

    public string CreateToken(int userId, string purpose, TimeSpan lifetime, string? data = null)
    {
        var token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        var now = NowIso();
        var expiresAt = DateTime.UtcNow.Add(lifetime).ToString("o");
        return WriteTx((conn, tx) =>
        {
            // Opportunistic sweep instead of a dedicated background worker: tokens are single-use and this
            // table only ever grows by the trickle of verify/reset requests, so piggybacking the cleanup on
            // every new token keeps it from accumulating stale rows.
            conn.Execute("DELETE FROM Tokens WHERE ExpiresAt <= @now", new { now }, tx);
            conn.Execute("INSERT INTO Tokens (Token, UserId, Purpose, ExpiresAt, Data) VALUES (@token, @userId, @purpose, @expiresAt, @data)",
                new { token, userId, purpose, expiresAt, data }, tx);
            return token;
        });
    }

    // UserId is long, not int: Dapper's record materialization matches the reader's column type (SQLite
    // INTEGER round-trips as Int64) exactly against the constructor signature, so an int parameter here fails.
    private record TokenRow(long UserId, string Purpose, string ExpiresAt, string? Data);

    public int? ConsumeToken(string? token, string purpose) => ConsumeTokenWithData(token, purpose)?.UserId;

    public (int UserId, string? Data)? ConsumeTokenWithData(string? token, string purpose)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        return WriteTx<(int, string?)?>((conn, tx) =>
        {
            var row = conn.QueryFirstOrDefault<TokenRow>(
                "SELECT UserId, Purpose, ExpiresAt, Data FROM Tokens WHERE Token = @token", new { token }, tx);
            if (row is null) return null;
            // One-time use: delete on read regardless of outcome, so a leaked/reused link can never be replayed.
            conn.Execute("DELETE FROM Tokens WHERE Token = @token", new { token }, tx);
            if (row.Purpose != purpose || string.CompareOrdinal(row.ExpiresAt, NowIso()) <= 0) return null;
            return ((int)row.UserId, row.Data);
        });
    }
}
