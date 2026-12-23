using Phonix.Api.Models;

namespace Phonix.Api.Data;

// The data-access contract for the whole application. The live implementation is the SQLite-backed
// SqliteDataStore; the legacy JSON StoreData satisfies the SAME interface and is kept only as the one-time
// bootstrap seed source. Every controller/service depends on this contract, so the backend is a one-line
// DI change.
//
// Deliberately EXCLUDED from this contract (they are JSON-persistence internals, not data operations):
// MarkDirty, PersistNow, SaveIfChanged, and the DataFilePath property. Those stay on the concrete StoreData.
// The backup/snapshot members ARE part of the contract, because the backup controller is
// implementation-agnostic and SQLite exports/imports the same snapshot shape.
public interface IDataStore
{
    // ── Pricing / USD rate ──────────────────────────────────────────────────────────────────────────
    bool ApplyUsdRate(long tomanPerUsd);
    PricingSettings GetSettings();
    void SetUsdRate(long manualToman, bool auto);
    void UpdateSettings(PricingSettings settings);

    // ── Identity verification levels ────────────────────────────────────────────────────────────────
    void HealVerificationLevels();
    AppUser? SetVerificationLevel(int userId, int level);

    // ── Categories ──────────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<Category> GetCategories();
    Category? GetCategory(int id);
    int CountProducts(int categoryId);
    Category AddCategory(Category category);
    bool UpdateCategory(Category category);
    bool DeleteCategory(int id);

    // ── Products + delivery templates ───────────────────────────────────────────────────────────────
    IReadOnlyList<Product> GetProducts(int? categoryId = null, string? search = null);
    Product? GetProduct(int id);
    Product AddProduct(Product product);
    bool UpdateProduct(Product product);
    bool DeleteProduct(int id);
    IReadOnlyList<ProductDeliveryTemplate> GetDeliveryTemplates(int productId);
    ProductDeliveryTemplate? AddDeliveryTemplate(int productId, string title, string content);
    bool DeleteDeliveryTemplate(int productId, int templateId);

    // ── Stock pool (virtual inventory of ready-to-deliver items) ────────────────────────────────────
    IReadOnlyList<StockItem> GetStockItems(int? productId = null);
    StockItem? GetStockItem(int id);
    List<StockItem> AddStockItems(int productId, IEnumerable<string> contents, string? addedBy);
    // Only Available↔Disabled and Reserved→Available (release) transitions are honored; Delivered is final.
    bool SetStockItemStatus(int id, StockItemStatus status);
    bool DeleteStockItem(int id); // refused for Delivered items — they are the audit trail of what a buyer got
    // Atomically reserves the oldest Available item of the product for an order unit (null = pool empty).
    StockItem? PullStockItem(int productId, int orderId, int unitId);
    // Marks the item reserved for this unit as Delivered once the unit's delivery actually goes through.
    bool MarkStockItemDelivered(int orderId, int unitId);

    // ── Per-seat customer submissions (a picture + note filed for ONE seat of a shared account) ─────
    IReadOnlyList<SeatSubmission> GetSeatSubmissions(SeatSubmissionStatus? status = null);
    IReadOnlyList<SeatSubmission> GetSeatSubmissionsForUnit(int orderId, int unitId);
    // The buyer's own entries across every order — what their panel needs to know which seats are closed.
    IReadOnlyList<SeatSubmission> GetUserSeatSubmissions(int userId);
    SeatSubmission? GetSeatSubmission(int id);
    // Creates the seat's submission, or replaces the one already there. Null when the existing entry has been
    // reviewed — from that point it's frozen and only staff can reopen it.
    SeatSubmission? SaveSeatSubmission(SeatSubmission input);
    SeatSubmission? ReviewSeatSubmission(int id, string? reviewedBy, string? note);
    SeatSubmission? ReopenSeatSubmission(int id, string? note, string? reopenedBy = null); // hands the seat back for a correction
    // Turns the seat down: wipes what the customer sent, hands the seat back to them, and notifies them — all
    // in one transaction. The picture is not this layer's to erase, so the id it just detached is returned for
    // the caller to remove from storage.
    SeatRejection? RejectSeatSubmission(int id, string? rejectedBy, string? reason);

    // ── Seat warranty enforcement (staff only) ──────────────────────────────────────────────────────
    // The row that carries staff decisions for ONE seat, created on the spot when the buyer has never filed
    // anything for it (Status NotFiled — a stub, not a queue entry). Returns the row already there otherwise.
    SeatSubmission EnsureSeatSubmission(SeatSubmission stub);
    // Sends warning 1 or 2 for a seat: records that it went out, with the text the buyer was shown, and
    // notifies them in the same write. Null when that level has already been sent.
    SeatSubmission? WarnSeat(int id, int level, string? by, string message);
    // Takes one seat out of warranty. The reason is what the buyer is shown in place of the account details.
    SeatSubmission? RevokeSeat(int id, string? by, string reason);
    // Hands the warranty back: the seat returns to exactly what it was, the buyer's own entry included.
    SeatSubmission? RestoreSeat(int id, string? by);

    // ── Stock accounts (multi-seat shared subscriptions; slots are generated, never typed) ──────────
    IReadOnlyList<StockAccount> GetStockAccounts(int? productId = null);
    StockAccount? GetStockAccount(int id);
    // Persists the account and auto-generates its `Capacity` slots (A0, A1, … — see StockAccount.SlotLabel).
    StockAccount AddStockAccount(StockAccount account);
    // Refused once any slot is Delivered, so a sold account's history can't vanish by accident. `force` is the
    // deliberate override for accounts that are done with — a finished/expired subscription, or a test account —
    // and it releases nothing: the buyer's already-delivered credentials stay on their order.
    bool DeleteStockAccount(int id, bool force = false);
    bool SetStockAccountDisabled(int id, bool disabled);
    // Edits an account's credentials/metadata in place, keeping its Id and every slot's lifecycle. A null
    // `encryptedPassword` keeps the stored one. Capacity may only grow (new slots are appended) or shrink down
    // to the last non-Available slot. Returns the updated account, or null when it doesn't exist / the requested
    // capacity would drop a slot that is in use.
    StockAccount? UpdateStockAccount(int id, string username, string? encryptedPassword, string plan, string planType,
        int capacity, int months);
    // Same transition rules as SetStockItemStatus, applied to one slot of one account.
    bool SetStockSlotStatus(int accountId, int slotId, StockItemStatus status);
    // Atomically reserves `count` CONSECUTIVE Available slots on a single enabled account of the product
    // (first account — by Id — that can seat the whole request; ones that can't are skipped). Null = no
    // account has a large-enough consecutive run.
    // `planType` restricts the search to accounts bound to that plan type (accounts with no bound type serve
    // any); empty matches every account of the product.
    (StockAccount Account, List<StockSlot> Slots)? ReserveStockSlots(int productId, int count, string planType, int orderId, int unitId);
    // Multi-inventory allocation: reserves up to `count` Available seats for (orderId, unitId), matching
    // accounts by product + plan type + subscription months (months <= 0 matches any), oldest account first,
    // taking every free seat from each compatible account until `count` is held or the pool is exhausted. Seats
    // already held for this unit count toward the total (idempotent). The result reports the held groups and
    // whether the count was fully met; when it wasn't, the held seats stay Reserved for the waiting queue.
    SeatReservation ReserveSeatsAcrossAccounts(int productId, int months, string planType, int count, int orderId, int unitId);
    // Marks every slot reserved for this unit as Delivered / releases them back to Available.
    // Takes delivered (or still-reserved) seats back from the customers holding them and puts them up for
    // sale again, stamping each affected order unit with the reason — see FreeDeliveredSlots. Returns one
    // entry per affected unit so the caller can tell those customers.
    IReadOnlyList<FreedSeats> FreeDeliveredSlots(int accountId, IReadOnlyList<int> slotIds, string reason, string? by);
    bool MarkStockSlotsDelivered(int orderId, int unitId);
    bool ReleaseStockSlots(int orderId, int unitId);
    // Rewrites an already-delivered unit's content (and the order's aggregate) — used to re-apply the current
    // slot-delivery format to accounts that were delivered before the format changed.
    bool UpdateDeliveredUnitContent(int orderId, int unitId, string content);

    // ── Users ───────────────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<AppUser> GetUsers(string? search = null, UserRole? role = null, bool? blocked = null);
    AppUser? GetUser(int id);
    bool UpdateUser(int id, Action<AppUser> mutate);
    bool DeleteUser(int id);
    bool UsernameExists(string username);
    AppUser? GetUserByUsername(string username);
    string? SetUsername(int userId, string username);
    bool EmailExists(string email);
    string? SetEmail(int userId, string email);
    AppUser? FindByLogin(string identifier);
    // Claims one verification-email send for this account within a rolling hour, or refuses and returns the
    // moment the next one becomes available.
    (bool Allowed, DateTime? RetryAtUtc) TryConsumeVerificationSend(int userId, int maxPerHour);
    AppUser RegisterUser(AppUser user);
    // Signup for anything reachable by two requests at once: settles uniqueness inside the insert's own write
    // lock, so a raced username/e-mail is a clean conflict rather than a duplicate account or a 500.
    (AppUser? User, string? Error) TryRegisterUser(AppUser user);
    void EnsureOwnerFromEnvironment();

    // ── Subscription plans ──────────────────────────────────────────────────────────────────────────
    IReadOnlyList<SubscriptionPlan> GetPlans();
    SubscriptionPlan AddPlan(SubscriptionPlan plan);
    bool UpdatePlan(SubscriptionPlan plan);
    bool DeletePlan(int id);

    // ── Staff / auth / 2FA / one-time tokens ────────────────────────────────────────────────────────
    StaffResult PromoteToStaff(string username, UserRole role, IEnumerable<string> permissions);
    bool SetUserPermissions(int userId, IEnumerable<string> permissions);
    string RotateSecurityStamp(int userId);
    bool SetTwoFactorSecret(int userId, string secret);
    bool SetTwoFactorEnabled(int userId, bool enabled);
    string CreateToken(int userId, string purpose, TimeSpan lifetime, string? data = null);
    int? ConsumeToken(string? token, string purpose);
    // Like ConsumeToken, but also hands back the payload a purpose like "change-email" stashed at creation.
    (int UserId, string? Data)? ConsumeTokenWithData(string? token, string purpose);

    // ── Admin sidebar badges ────────────────────────────────────────────────────────────────────────
    AdminBadgeCounts GetAdminBadgeCounts();

    // ── Live chat ───────────────────────────────────────────────────────────────────────────────────
    ChatConversation? GetUserConversation(int userId);
    void CloseUserConversation(int userId);
    ChatConversation? GetConversation(int id);
    IReadOnlyList<ChatConversation> GetConversations();
    // viaTelegram: written from the customer bot — answers then go back to the customer's Telegram too.
    ChatConversation SendUserMessage(int userId, string userName, string body, bool viaTelegram = false);
    ChatConversation? AddAdminMessage(int conversationId, string authorName, string body);
    void MarkConversationRead(int conversationId, bool byAdmin);
    bool CloseConversation(int id);
    int CountUnreadForUser(int userId);
    int UnreadChatsForAdmin();
    int UnreadMessagesForAdmin(ChatConversation conv);

    // ── Bank cards (level-1 identity) ───────────────────────────────────────────────────────────────
    IReadOnlyList<BankCard> GetAllCards(BankCardStatus? status = null);
    IReadOnlyList<BankCard> GetUserCards(int userId);
    BankCard? GetCard(int id);
    AddCardResult AddCard(int userId, string cardNumber, string holderName, string cardImage);
    // Corrects a card of the user's own that was rejected, and sends it back for review — rejected only,
    // see UpdateCard. Same result shape as AddCard: the card, or the first thing wrong with the input.
    AddCardResult UpdateCard(int userId, int cardId, string cardNumber, string holderName, string cardImage);
    BankCard? SetCardStatus(int id, BankCardStatus status, string? note);
    // A staff decision (panel or bot): applied only while the card is still Pending — see Decision.
    Decision<BankCard> DecideCard(int id, BankCardStatus status, string? note, string via, string? by);
    void SetCardTelegramMessage(int id, long chatId, int messageId);
    bool DeleteCard(int id);

    // ── Product comments ────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<Comment> GetComments(int? productId = null, CommentStatus? status = null);
    IReadOnlyList<Comment> GetApprovedForProduct(int productId);
    Comment AddComment(Comment c);
    bool SetCommentStatus(int id, CommentStatus status);
    bool SetCommentFeaturedOnHome(int id, bool on);
    IReadOnlyList<Comment> GetHomeTestimonials();
    Comment? AddReply(int parentId, string body, string author);
    bool DeleteComment(int id);

    // ── Telegram backup/alert settings ──────────────────────────────────────────────────────────────
    TelegramSettings GetTelegramSettings();
    void UpdateTelegramSettings(TelegramSettings settings);
    // The customer bot's own settings (see TelegramSettings.CustomerBot*). token: null = keep, "" = remove.
    // The support bot's own settings (see TelegramSettings.SupportBot*). token: null = keep, "" = remove.
    void SetSupportBot(bool enabled, string? token, string? username, string chatId);
    // shop / codeMinutes / sales / admin: null = keep. Everything but the token switches off with the bot.
    void SetCustomerBot(bool enabled, bool isPublic, string? token, string? username, bool? shop = null, int? codeMinutes = null,
        bool? sales = null, bool? admin = null);
    // The customer bot's premium emoji. premium / emoji: null = keep; emoji replaces the whole map.
    void SetCustomerBotLook(bool? premium, IReadOnlyDictionary<string, string>? emoji);

    // Linking a customer's account to their chat with the customer bot. A chat belongs to one account: linking it
    // to a new one releases it from the old. Unlink by chat is for when the customer stops or blocks the bot.
    AppUser? FindUserByTelegramChat(long chatId);
    // The Telegram-only account a chat buys with when it has no linked site account (see AppUser.TelegramGuestChatId).
    AppUser? FindTelegramGuest(long chatId);
    AppUser EnsureTelegramGuest(long chatId, string name);
    bool LinkTelegram(int userId, long chatId, string? username);
    bool UnlinkTelegram(int userId);
    void UnlinkTelegramChat(long chatId);
    // The one-time code mailed to a customer for linking: 24 digits, single use, and only the newest one per
    // account works. Redeemed with ConsumeToken(code, TelegramCustomerBot.CodePurpose).
    string CreateTelegramLinkCode(int userId, TimeSpan lifetime);
    void RecordTelegramBackup(bool success, string error);

    // ── Discount codes ──────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<DiscountCode> GetDiscountCodes();
    DiscountCode AddDiscountCode(DiscountCode code);
    bool UpdateDiscountCode(DiscountCode code);
    bool DeleteDiscountCode(int id);
    DiscountResult ResolveDiscount(string? code, IReadOnlyList<DiscountLine> lines);

    // ── Email settings ──────────────────────────────────────────────────────────────────────────────
    EmailSettings GetEmailSettings();
    void UpdateEmailSettings(EmailSettings settings);

    // ── Mailbox (inbound IMAP) settings ─────────────────────────────────────────────────────────────
    // Returns the password DECRYPTED, ready to hand to MailKit; the controller strips it before it goes out
    // over the wire. UpdateMailboxSettings encrypts on the way in and treats an empty password as
    // "keep the stored one", so saving the form doesn't wipe a credential the UI never received.
    MailboxSettings GetMailboxSettings();
    void UpdateMailboxSettings(MailboxSettings settings);

    // ── V2Ray panels (owner-configured provisioning targets) ────────────────────────────────────────
    // Panels come back with passwords DECRYPTED, ready for the connector; the controller strips them before
    // they reach the browser. AddV2RayPanel returns the stored panel (with its assigned id).
    IReadOnlyList<V2RayPanel> GetV2RayPanels();
    V2RayPanel? GetV2RayPanel(int id);
    V2RayPanel AddV2RayPanel(V2RayPanel panel);
    V2RayPanel? UpdateV2RayPanel(int id, V2RayPanel panel);
    bool DeleteV2RayPanel(int id);
    void RecordV2RayPanelCheck(int id, bool ok, string error, int inboundCount);

    // ── V2Ray sales catalogue (categories + plans) ──────────────────────────────────────────────────
    IReadOnlyList<V2RayCategory> GetV2RayCategories();
    V2RayCategory AddV2RayCategory(V2RayCategory category);
    V2RayCategory? UpdateV2RayCategory(V2RayCategory category);
    bool DeleteV2RayCategory(int id);

    IReadOnlyList<V2RayPlan> GetV2RayPlans();
    V2RayPlan? GetV2RayPlan(int id);
    V2RayPlan AddV2RayPlan(V2RayPlan plan);
    V2RayPlan? UpdateV2RayPlan(V2RayPlan plan);
    bool DeleteV2RayPlan(int id);

    // ── V2Ray service monitoring (warnings + panel clean-up) ────────────────────────────────────────
    V2RayAlertSettings GetV2RayAlertSettings();
    V2RayAlertSettings UpdateV2RayAlertSettings(V2RayAlertSettings alerts);
    IReadOnlyList<V2RayServiceRef> GetV2RayServices();
    V2RayNotifyTarget? ClaimV2RayWarning(int orderId, int unitId, bool expiry, bool volume, string expiresFa, string remainingFa);
    V2RayNotifyTarget? MarkV2RayPanelDeleted(int orderId, int unitId, string reason, bool notify);

    // ── WireGuard (W-UI) panels — same contract as the V2Ray panels above ───────────────────────────
    // Panels come back with credentials DECRYPTED, ready for the connector; the controller strips them
    // before they reach the browser. AddWireGuardPanel returns the stored panel (with its assigned id).
    IReadOnlyList<WireGuardPanel> GetWireGuardPanels();
    WireGuardPanel? GetWireGuardPanel(int id);
    WireGuardPanel AddWireGuardPanel(WireGuardPanel panel);
    WireGuardPanel? UpdateWireGuardPanel(int id, WireGuardPanel panel);
    bool DeleteWireGuardPanel(int id);
    void RecordWireGuardPanelCheck(int id, bool ok, string error, int interfaceCount, string version);

    // ── WireGuard sales catalogue (categories + plans) ──────────────────────────────────────────────
    IReadOnlyList<WireGuardCategory> GetWireGuardCategories();
    WireGuardCategory AddWireGuardCategory(WireGuardCategory category);
    WireGuardCategory? UpdateWireGuardCategory(WireGuardCategory category);
    bool DeleteWireGuardCategory(int id);

    IReadOnlyList<WireGuardPlan> GetWireGuardPlans();
    WireGuardPlan? GetWireGuardPlan(int id);
    WireGuardPlan AddWireGuardPlan(WireGuardPlan plan);
    WireGuardPlan? UpdateWireGuardPlan(WireGuardPlan plan);
    bool DeleteWireGuardPlan(int id);

    // ── Content: hero slides ────────────────────────────────────────────────────────────────────────
    IReadOnlyList<HeroSlide> GetHeroSlides();
    HeroSlide? GetHeroSlide(int id);
    HeroSlide AddHeroSlide(HeroSlide s);
    bool UpdateHeroSlide(HeroSlide s);
    bool DeleteHeroSlide(int id);

    // ── Content: home categories ────────────────────────────────────────────────────────────────────
    IReadOnlyList<HomeCategory> GetHomeCategories();
    HomeCategory? GetHomeCategory(int id);
    HomeCategory AddHomeCategory(HomeCategory c);
    bool UpdateHomeCategory(HomeCategory c);
    bool DeleteHomeCategory(int id);

    // ── Content: showcase cards ─────────────────────────────────────────────────────────────────────
    IReadOnlyList<Showcase> GetShowcase();
    Showcase? GetShowcaseItem(int id);
    Showcase AddShowcase(Showcase s);
    bool UpdateShowcase(Showcase s);
    bool DeleteShowcase(int id);

    // ── Content: blog posts ─────────────────────────────────────────────────────────────────────────
    IReadOnlyList<BlogPost> GetBlogPosts();
    BlogPost? GetBlogPost(int id);
    BlogPost AddBlogPost(BlogPost p);
    bool UpdateBlogPost(BlogPost p);
    bool DeleteBlogPost(int id);

    // ── Content: site content + advanced settings ───────────────────────────────────────────────────
    SiteContent GetSiteContent();
    void UpdateSiteContent(SiteContent c);

    // The panel's image library (see MediaLibrary). Remove hands back what it took out, or null when the id
    // wasn't listed.
    IReadOnlyList<MediaItem> GetMediaLibrary();
    void AddMediaItem(MediaItem item);
    MediaItem? RemoveMediaItem(string id);

    // Product tutorials (see Tutorial). Save inserts when Id is 0 and replaces otherwise, handing back the saved
    // tutorial and the videos the edit dropped, so their files can be deleted; null when the id doesn't exist.
    IReadOnlyList<Tutorial> GetTutorials();
    (Tutorial Saved, List<TutorialVideo> Dropped)? SaveTutorial(Tutorial tutorial);
    Tutorial? DeleteTutorial(int id);
    AdvancedSettings GetAdvancedSettings();
    void UpdateAdvancedSettings(AdvancedSettings s);

    // ── Finance: payment methods + settings ─────────────────────────────────────────────────────────
    IReadOnlyList<PaymentMethod> GetPaymentMethods();
    PaymentMethod? GetPaymentMethod(int id);
    PaymentMethod AddPaymentMethod(PaymentMethod m);
    bool UpdatePaymentMethod(PaymentMethod m);
    bool DeletePaymentMethod(int id);
    PaymentSettings GetPaymentSettings();
    // The automatic card-to-card gateway: its credentials (decrypted on read), and the payments waiting on it.
    ResidSettings GetResidSettings();
    void UpdateResidSettings(ResidSettings settings);
    Transaction? AttachGatewayLink(int id, string provider, ResidLink link);
    bool SetGatewayStatus(int id, string status);
    IReadOnlyList<Transaction> GetPendingGatewayTransactions(string provider);
    Transaction? GetTransactionByCode(string code);
    void UpdatePaymentSettings(PaymentSettings s);

    // ── Finance: transactions + withdrawals ─────────────────────────────────────────────────────────
    IReadOnlyList<Transaction> GetTransactions(TxStatus? status = null);
    // Paged in SQL. Prefer this over GetTransactions for anything user-facing: the ledger never shrinks.
    (IReadOnlyList<Transaction> Items, int Total) GetTransactionsPage(TxStatus? status, int page, int pageSize);
    Transaction? GetTransaction(int id);
    IReadOnlyList<Transaction> GetUserTransactions(int userId);
    Transaction AddTransaction(Transaction t);
    bool SetTransactionStatus(int id, TxStatus status, string via, string? note);
    // A staff decision (panel or bot): applied only while the transaction is still Pending — see Decision.
    Decision<Transaction> DecideTransaction(int id, TxStatus status, string via, string? note, string? by);
    void SetTransactionTelegramMessage(int id, long chatId, int messageId);
    WithdrawalResult RequestWithdrawal(int userId, long amount, string destination);

    // ── Notifications ───────────────────────────────────────────────────────────────────────────────
    Notification AddNotification(int? userId, string title, string body, string? link = null);
    // The same private notification to many customers, in one transaction — the panel's targeted broadcast.
    IReadOnlyList<Notification> AddNotifications(IReadOnlyList<int> userIds, string title, string body, string? link = null);
    IReadOnlyList<Notification> GetUserNotifications(int userId);
    IReadOnlyList<Notification> GetAllNotifications();
    int CountUnread(int userId);
    void MarkNotificationsRead(int userId);
    bool DeleteNotification(int id);

    // ── Favorites ───────────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<int> GetFavorites(int userId);
    bool ToggleFavorite(int userId, int productId);

    // ── Plan types ──────────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<string> GetPlanTypes();
    bool AddPlanType(string name);
    bool RenamePlanType(string oldName, string newName);
    bool RemovePlanType(string name);

    // ── KYC (level-2 identity) ──────────────────────────────────────────────────────────────────────
    IReadOnlyList<KycRequest> GetAllKyc(KycStatus? status = null);
    KycRequest? GetKycForUser(int userId);
    KycRequest SubmitKyc(KycRequest input);
    KycRequest? SetKycStatus(int id, KycStatus status, string? note);
    // A staff decision (panel or bot): applied only while the request is still Pending — see Decision.
    Decision<KycRequest> DecideKyc(int id, KycStatus status, string? note, string via, string? by);
    // Corrects a decision already applied, either way round (the panel's "لغو تأیید" and its "تأیید" on a
    // rejected request): only a request that is already decided, and un-approving takes the user back off
    // level 2 — see OverrideKyc.
    Decision<KycRequest> OverrideKyc(int id, KycStatus status, string? note, string via, string? by);
    // Deletes the record so the user can submit level 2 afresh; drops the tier when the record was approved.
    bool DeleteKyc(int id);
    void SetKycTelegramMessage(int id, long chatId, int messageId);

    // ── Orders + fulfilment + referrals ─────────────────────────────────────────────────────────────
    IReadOnlyList<Order> GetOrders(OrderStatus? status = null);
    // Paged in SQL — see GetTransactionsPage.
    (IReadOnlyList<Order> Items, int Total) GetOrdersPage(OrderStatus? status, int page, int pageSize);
    IReadOnlyList<Order> GetUserOrders(int userId);
    Order? GetOrder(int id);
    void RefreshAllUserOrderStats();
    // lockedPrices: the unit price this buyer was quoted for a (product, plan) when they committed to paying,
    // honoured in place of the catalogue's current price. See IPriceLock.
    PlaceOrderResult PlaceOrder(AppUser user, IEnumerable<(int productId, int quantity, int? planId)> items,
        string paymentMethod, bool fromWallet, string? discountCode = null, int? paymentMethodId = null,
        RemainderPayment? payment = null, bool customerCheckout = false, IReadOnlyList<OrderLineInfo>? lineInfo = null,
        IReadOnlyDictionary<(int productId, int? planId), long>? lockedPrices = null, BotCheckout? bot = null);
    Order? SetOrderStatus(int id, OrderStatus status, string? changedBy = null, string? reason = null);
    Order? DeliverOrder(int id, string content, string? changedBy = null);
    Order? SaveUnitDraft(int orderId, int unitId, string content, string? changedBy = null);
    (Order? order, bool justCompleted) DeliverUnit(int orderId, int unitId, string content, string? changedBy = null);
    // The orders-group message that showed this account, so a decision made on the site can rewrite it.
    void SetUnitTelegramMessage(int orderId, int unitId, long chatId, int messageId);
    bool SetUnitV2Ray(int orderId, int unitId, V2RayAccount account);
    bool SetUnitWireGuard(int orderId, int unitId, WireGuardAccount account);
    (Order order, OrderUnit unit)? FindUnitByWireGuardToken(string token);
    IReadOnlyList<WireGuardServiceRef> GetWireGuardServices();
    V2RayNotifyTarget? ClaimWireGuardWarning(int orderId, int unitId, bool expiry, bool volume, string expiresFa, string remainingFa);
    V2RayNotifyTarget? MarkWireGuardPanelDeleted(int orderId, int unitId, string reason, bool notify);
    (Order order, OrderUnit unit)? FindUnitByV2RayToken(string token);
    // Flags/clears a unit as waiting for inventory (its held seats stay Reserved until the pool can complete it).
    bool SetUnitWaitingForInventory(int orderId, int unitId, bool waiting);
    // Preparing orders that still have at least one unit waiting for inventory, oldest first — the FIFO queue
    // the pool drains when new compatible stock is added.
    IReadOnlyList<Order> GetOrdersWaitingForInventory();
    IReadOnlyList<Order> GetOrdersAwaitingV2Ray();
    // applyPenalty: false for a cancellation the customer didn't choose (staff rejecting a receipt/order).
    // onlyIfAwaitingPayment: refuse unless the order is still waiting for its payment decision — the receipts
    // page and a customer's own cancel, which must never undo a payment already approved (here or in Telegram).
    // Deletes an order and hands back whatever it still holds — the owner's cleanup after a cancellation,
    // not a substitute for one. See DeleteOrder.
    bool DeleteOrder(int id);
    OrderActionResult CancelOrder(int id, string? changedBy = null, string? reason = null, bool applyPenalty = true,
        bool onlyIfAwaitingPayment = false);
    // The orders page's «تأیید رسید»: only for an order still waiting for its payment decision; approves its
    // pending receipt with it.
    OrderActionResult ApproveOrderPayment(int id, string? approvedBy);
    // Rejects ONE account of an order: refunds its price after discount, returns its stock, and settles the
    // order once no account is left pending. Returns the refunded amount.
    (Order? order, long refunded, string? error) RejectUnit(int orderId, int unitId, string? reason, string? changedBy = null);
    // Claims the right to announce an order to the Telegram orders group. Returns true exactly once per
    // order — every later caller gets false — so no approval path can post the accounts twice.
    bool TryClaimOrderBotNotification(int orderId);
    // Per-account counterpart: whoever claims it is the one that posts that account to the orders group. Two
    // paths race for it — the announce that follows an approval, and the self-provisioning that finishes on
    // its own schedule — and exactly one must win.
    bool TryClaimUnitBotNotification(int orderId, int unitId);
    IReadOnlyList<RenewalReminder> CollectDueRenewalReminders(int hoursBefore);
    IReadOnlyList<ReferralEarning> GetReferralEarnings(int referrerId);
    int CountReferredUsers(int referrerId);

    // ── Support tickets ─────────────────────────────────────────────────────────────────────────────
    IReadOnlyList<Ticket> GetTickets(TicketStatus? status = null);
    IReadOnlyList<Ticket> GetUserTickets(int userId);
    Ticket? GetTicket(int id);
    // The support group's message for a ticket / live-chat thread (see ITelegramSupportBot).
    void SetTicketTelegramMessage(int id, long chatId, int messageId);
    void SetConversationTelegramMessage(int id, long chatId, int messageId);
    Ticket CreateTicket(int userId, string userName, string subject, string department, string body,
        TicketPriority priority = TicketPriority.Medium, string attachment = "");
    Ticket CreateTicketForUser(int userId, string userName, string subject, string department, string body,
        string authorName, TicketPriority priority = TicketPriority.Medium, string attachment = "");
    Ticket? ReplyTicket(int id, string author, string body, bool isAdmin, string? attachment = null);
    bool SetTicketStatus(int id, TicketStatus status);
    // Closes tickets nobody has written on for `idleFor` and returns them, so the caller can notify.
    IReadOnlyList<Ticket> CloseIdleTickets(TimeSpan idleFor);

    // ── Backup / snapshot (implementation-agnostic; SQLite will export/import the same shape) ──────────
    string SerializeSnapshot();
    StoreSnapshot? DeserializeSnapshot(string json);
    void LoadSnapshot(StoreSnapshot s);
    void Save();
    string SerializeSection(BackupSection section);
    void RestoreSection(BackupSection section, StoreSnapshot s);
    void RecordBackup(string section, string target, bool ok, string error);
    IReadOnlyList<BackupLogEntry> GetBackupLog();
    int MigrateFigmaImagesToWebp();
}
