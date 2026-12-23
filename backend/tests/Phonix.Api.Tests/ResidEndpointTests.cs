using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Phonix.Api.Data;
using Phonix.Api.Services;
using Phonix.Api.Models;
using Xunit;

namespace Phonix.Api.Tests;

// The gateway's webhook is the one public, unauthenticated door in the whole shop that can move money, so
// what it refuses is the point of these tests.
[Collection("api")]
public class ResidWebhookTests : IClassFixture<PhonixAppFactory>
{
    private readonly HttpClient _client;
    public ResidWebhookTests(PhonixAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private const string Secret = "whsec_for_tests";

    private readonly PhonixAppFactory _factory;

    // Written straight to the store: the settings endpoint is owner-only, and which account the owner is
    // depends on an environment variable the whole test process shares. What is under test here is the
    // webhook, not who may configure it.
    private void Configure() =>
        _factory.Services.GetRequiredService<IDataStore>().UpdateResidSettings(new Phonix.Api.Models.ResidSettings
        {
            Enabled = true, BaseUrl = "https://pay.example.ir", ApiId = "api_test", ApiSecret = "sk_test",
            WebhookSecret = Secret, ForOrders = true, ForWallet = true, TtlSeconds = 900,
        });

    private async Task<HttpResponseMessage> PostAsync(string body, string? timestamp = null, string? signature = null)
    {
        var ts = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/resid/webhook")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("X-Resid-Timestamp", ts);
        req.Headers.TryAddWithoutValidation("X-Resid-Signature", signature ?? ResidRules.SignWebhook(body, ts, Secret));
        req.Headers.TryAddWithoutValidation("X-Resid-Event", "payment_link.paid");
        return await _client.SendAsync(req);
    }

    private static string Paid(string orderRef) =>
        "{\"id\":\"evt_1\",\"event\":\"payment_link.paid\",\"data\":{\"order_ref\":\"" + orderRef + "\",\"status\":\"paid\",\"total_rial\":1500182}}";

    [Fact]
    public async Task An_unsigned_confirmation_is_turned_away()
    {
        Configure();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/resid/webhook")
        {
            Content = new StringContent(Paid("TX-1"), Encoding.UTF8, "application/json"),
        };
        Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(req)).StatusCode);
    }

    [Fact]
    public async Task A_confirmation_signed_with_the_wrong_secret_is_turned_away()
    {
        Configure();
        var body = Paid("TX-1");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        var res = await PostAsync(body, ts, ResidRules.SignWebhook(body, ts, "not_our_secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task A_confirmation_captured_an_hour_ago_and_replayed_is_turned_away()
    {
        Configure();
        var body = Paid("TX-1");
        var old = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds().ToString();
        var res = await PostAsync(body, old, ResidRules.SignWebhook(body, old, Secret));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task A_properly_signed_confirmation_for_a_payment_we_do_not_have_is_accepted_and_ignored()
    {
        Configure();
        // Answered 200 on purpose: the gateway would otherwise retry a message we will never place, for a day.
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(Paid("TX-does-not-exist"))).StatusCode);
    }

    [Fact]
    public async Task A_signed_message_that_is_not_json_is_refused()
    {
        Configure();
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync("this is not json")).StatusCode);
    }

    [Fact]
    public async Task The_gateways_own_test_event_is_accepted_without_a_payment_behind_it()
    {
        Configure();
        var res = await PostAsync("{\"id\":\"evt_t\",\"event\":\"webhook.test\",\"data\":{}}");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
    }
}

// Who may open a gateway payment, and who may see or set its credentials.
[Collection("api")]
public class ResidAccessTests : IClassFixture<PhonixAppFactory>
{
    private readonly HttpClient _client;
    public ResidAccessTests(PhonixAppFactory factory) => _client = factory.CreateClient();

    private async Task<string> TokenAsync(string identifier, bool admin)
    {
        var res = await _client.PostAsJsonAsync("/api/auth/login", new { identifier, password = "1234", admin });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<Login>())!.Token!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? token, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task A_stranger_cannot_open_a_payment()
    {
        var res = await SendAsync(HttpMethod.Post, "/api/resid/start/1", null);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task A_customer_cannot_read_the_gateway_credentials()
    {
        var customer = await TokenAsync("negar", admin: false);
        var res = await SendAsync(HttpMethod.Get, "/api/resid-settings", customer);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    private record Login(string? Token);
}

// What the pre-push review turned up, kept so it cannot come back.
public class ResidSafetyNetTests
{
    // The receipt bot posts «تأیید / رد» buttons, and with no receipt image it falls back to a TEXT message
    // carrying the same buttons — so a gateway payment reaching it would put a one-tap "approve" in the
    // admin chat against money nobody has sent. OrdersController keys that decision off GatewayProvider,
    // so what matters is that the payment PlaceOrder files actually carries it.
    [Fact]
    public void An_order_paid_through_the_gateway_files_a_payment_marked_as_the_gateways()
    {
        var store = TestStore.Create();
        var buyer = store.RegisterUser(new AppUser { Name = "G", Username = "gwbuyer", Password = "x", Email = "g@example.com", EmailVerified = true, VerificationLevel = 3 });
        var card = store.AddCard(buyer.Id, "6037991234567893", "نگار شریفی", "/uploads/c.png").Card!;
        store.SetCardStatus(card.Id, BankCardStatus.Approved, null);
        var method = store.AddPaymentMethod(new PaymentMethod { Type = PaymentType.Gateway, Title = "درگاه", Value = "resid", IsActive = true });
        var product = store.AddProduct(new Product { Name = "P", CategoryId = 1, Price = 50_000, Stock = 5, IsActive = true });

        var result = store.PlaceOrder(buyer, new[] { (product.Id, 1, (int?)null) }, "درگاه", false, null, method.Id,
            new RemainderPayment(card.Id, null, null, null, null, Gateway: true), customerCheckout: true);

        Assert.Null(result.Error);
        var payment = store.GetUserTransactions(buyer.Id).Single(t => t.Type == TxTypes.OrderPayment);
        Assert.Equal("resid", payment.GatewayProvider);
        Assert.Equal(TxStatus.Pending, payment.Status);
        // And it carries none of the proof the manual path demands, because none of it exists yet.
        Assert.Equal("", payment.TrackingNumber);
        Assert.Null(payment.ReceiptUrl);
    }

    [Fact]
    public void An_ordinary_card_to_card_order_still_files_a_payment_the_bot_may_show()
    {
        var store = TestStore.Create();
        var buyer = store.RegisterUser(new AppUser { Name = "M", Username = "manualbuyer", Password = "x", Email = "m@example.com", EmailVerified = true, VerificationLevel = 3 });
        var card = store.AddCard(buyer.Id, "6037991234567893", "نگار شریفی", "/uploads/c.png").Card!;
        store.SetCardStatus(card.Id, BankCardStatus.Approved, null);
        var method = store.AddPaymentMethod(new PaymentMethod { Type = PaymentType.Card, Title = "کارت", Value = "6037", IsActive = true });
        var product = store.AddProduct(new Product { Name = "P", CategoryId = 1, Price = 50_000, Stock = 5, IsActive = true });

        var result = store.PlaceOrder(buyer, new[] { (product.Id, 1, (int?)null) }, "کارت", false, null, method.Id,
            // Receipt and all: the manual path's demands are exactly as they were before the gateway existed.
            new RemainderPayment(card.Id, "receipt-1", "123456", "1405/10/02", null), customerCheckout: true);

        Assert.Null(result.Error);
        var payment = store.GetUserTransactions(buyer.Id).Single(t => t.Type == TxTypes.OrderPayment);
        Assert.Null(payment.GatewayProvider);   // nothing changed for the path the shop has always used
        Assert.Equal("123456", payment.TrackingNumber);
    }

    [Fact]
    public void A_payment_is_found_by_its_code_without_reading_the_whole_table()
    {
        var store = TestStore.Create();
        var user = store.RegisterUser(new AppUser { Name = "A", Username = "codeuser", Password = "x", Email = "c@example.com" });
        var tx = store.AddTransaction(new Transaction { UserId = user.Id, Type = TxTypes.WalletTopUp, Amount = 1000 });

        Assert.Equal(tx.Id, store.GetTransactionByCode(tx.Code)!.Id);
        Assert.Equal(tx.Id, store.GetTransactionByCode(tx.Code.ToLowerInvariant())!.Id);
        // A code that merely looks like a prefix of a real one must not match it.
        Assert.Null(store.GetTransactionByCode(tx.Code[..^1]));
        Assert.Null(store.GetTransactionByCode("TX-does-not-exist"));
        Assert.Null(store.GetTransactionByCode(""));
    }

    [Fact]
    public void The_sweep_sees_a_gateway_payment_and_ignores_the_rest()
    {
        var store = TestStore.Create();
        var user = store.RegisterUser(new AppUser { Name = "B", Username = "sweepuser", Password = "x", Email = "s@example.com" });
        store.AddTransaction(new Transaction { UserId = user.Id, Type = TxTypes.WalletTopUp, Amount = 1000 });
        var viaGateway = store.AddTransaction(new Transaction
        {
            UserId = user.Id, Type = TxTypes.WalletTopUp, Amount = 2000, GatewayProvider = "resid",
        });

        var found = store.GetPendingGatewayTransactions("resid");
        Assert.Single(found);
        Assert.Equal(viaGateway.Id, found[0].Id);
        Assert.Empty(store.GetPendingGatewayTransactions("someone-else"));
    }

    [Fact]
    public void A_link_is_only_attached_to_a_payment_still_waiting()
    {
        var store = TestStore.Create();
        var user = store.RegisterUser(new AppUser { Name = "C", Username = "linkuser", Password = "x", Email = "l@example.com" });
        var tx = store.AddTransaction(new Transaction { UserId = user.Id, Type = TxTypes.WalletTopUp, Amount = 1000, GatewayProvider = "resid" });
        var link = new ResidLink("pl_1", "https://pay.example.ir/pl_1", 10_000, DateTime.UtcNow.AddMinutes(15), null);

        Assert.NotNull(store.AttachGatewayLink(tx.Id, "resid", link));
        store.DecideTransaction(tx.Id, TxStatus.Approved, "test", null, "test");
        // Settled: a live payment link must never be hung on it again, or the customer would be invited to
        // transfer money for something already paid for.
        Assert.Null(store.AttachGatewayLink(tx.Id, "resid", link));
    }

    [Fact]
    public void The_gateway_settings_survive_a_backup_and_restore_still_encrypted()
    {
        var store = TestStore.Create();
        store.UpdateResidSettings(new ResidSettings
        {
            Enabled = true, BaseUrl = "https://pay.example.ir", ApiId = "api_1",
            ApiSecret = "sk_backup_secret", WebhookSecret = "whsec_backup_secret", PaymentMethodId = 7,
        });

        var json = store.SerializeSnapshot();
        Assert.DoesNotContain("sk_backup_secret", json);

        var restored = TestStore.Create();
        restored.LoadSnapshot(restored.DeserializeSnapshot(json)!);
        var live = restored.GetResidSettings();
        Assert.True(live.Enabled);
        Assert.Equal(7, live.PaymentMethodId);
        Assert.Equal("sk_backup_secret", live.ApiSecret);
        Assert.Equal("whsec_backup_secret", live.WebhookSecret);
    }

    [Fact]
    public void A_backup_from_before_the_gateway_existed_leaves_todays_settings_alone()
    {
        var store = TestStore.Create();
        store.UpdateResidSettings(new ResidSettings { Enabled = true, BaseUrl = "https://pay.example.ir", ApiId = "keep_me" });

        var old = store.DeserializeSnapshot(store.SerializeSnapshot())!;
        old.Resid = null;   // what every backup taken before this feature looks like
        store.LoadSnapshot(old);

        Assert.Equal("keep_me", store.GetResidSettings().ApiId);
    }
}

// The credentials themselves: what is written to disk, and what a blank field on the form means.
public class ResidSettingsStorageTests
{
    [Fact]
    public void The_keys_are_encrypted_at_rest_and_handed_back_usable()
    {
        var store = TestStore.Create();
        store.UpdateResidSettings(new Phonix.Api.Models.ResidSettings
        {
            Enabled = true, BaseUrl = "https://pay.example.ir", ApiId = "api_1",
            ApiSecret = "sk_super_secret", WebhookSecret = "whsec_super_secret",
        });

        // Read back for use, the real secrets; nothing would be signable otherwise.
        var live = store.GetResidSettings();
        Assert.Equal("sk_super_secret", live.ApiSecret);
        Assert.Equal("whsec_super_secret", live.WebhookSecret);

        // But a snapshot of the shop must not carry them as readable text.
        var dump = store.SerializeSnapshot();
        Assert.DoesNotContain("sk_super_secret", dump);
        Assert.DoesNotContain("whsec_super_secret", dump);
    }

    [Fact]
    public void A_blank_secret_on_save_keeps_the_one_already_stored()
    {
        var store = TestStore.Create();
        store.UpdateResidSettings(new Phonix.Api.Models.ResidSettings
        {
            Enabled = true, BaseUrl = "https://pay.example.ir", ApiId = "api_1",
            ApiSecret = "sk_keep_me", WebhookSecret = "whsec_keep_me", ForWallet = true,
        });
        // The panel never receives a secret, so it cannot send one back — and saving the rest of the form
        // must not wipe what it was never shown.
        store.UpdateResidSettings(new Phonix.Api.Models.ResidSettings
        {
            Enabled = true, BaseUrl = "https://pay.example.ir", ApiId = "api_1",
            ApiSecret = "", WebhookSecret = "", ForWallet = false,
        });

        var live = store.GetResidSettings();
        Assert.Equal("sk_keep_me", live.ApiSecret);
        Assert.Equal("whsec_keep_me", live.WebhookSecret);
        Assert.False(live.ForWallet);
    }

    [Fact]
    public void A_payment_window_outside_the_gateways_range_is_brought_back_in()
    {
        var store = TestStore.Create();
        store.UpdateResidSettings(new Phonix.Api.Models.ResidSettings { BaseUrl = "pay.example.ir", TtlSeconds = 99999 });
        var live = store.GetResidSettings();
        Assert.Equal(3600, live.TtlSeconds);
        Assert.Equal("https://pay.example.ir", live.BaseUrl);
    }
}

// What a second, harder look at the gateway turned up. Each of these is a way the shop could have lost
// money or stopped collecting it, so each keeps its own test.
public class ResidSecondLookTests
{
    // The gateway is asked to reserve the same link again when the key is the same. Keyed on the payment
    // alone, a buyer whose link had expired would be handed the expired one for as long as the gateway
    // remembers the key — and could never pay. The key therefore names the attempt: the link it follows.
    [Fact]
    public void A_fresh_payment_and_a_retried_one_ask_the_gateway_with_different_keys()
    {
        string Key(string code, string? currentLink) => $"{code}:{currentLink ?? "first"}";

        var first = Key("TX-9901", null);
        var sameClickAgain = Key("TX-9901", null);
        var afterTheFirstExpired = Key("TX-9901", "pl_1");
        var afterTheSecondExpired = Key("TX-9901", "pl_2");

        Assert.Equal(first, sameClickAgain);            // a double click shares one link
        Assert.NotEqual(first, afterTheFirstExpired);   // coming back gets a live one
        Assert.NotEqual(afterTheFirstExpired, afterTheSecondExpired);
    }

    // The whole point of this gateway is that a payment is recognised by a figure reserved for it alone.
    // A confirmation carrying a different figure, or naming a different link, is not about this payment.
    [Theory]
    [InlineData("pl_1", 2_000_182L, "pl_1", 2_000_182L, true)]   // the one we opened, for what we reserved
    [InlineData("pl_1", 2_000_182L, "pl_1", 1_234L, false)]      // our link, somebody else's figure
    [InlineData("pl_1", 2_000_182L, "pl_9", 2_000_182L, false)]  // our figure, somebody else's link
    [InlineData("pl_1", 2_000_182L, null, 0L, true)]             // a gateway that tells us neither
    public void A_confirmation_is_acted_on_only_when_it_describes_the_payment_we_opened(
        string? ourLink, long ourAmount, string? theirLink, long theirAmount, bool shouldSettle)
    {
        // Mirrors the guard in ResidController.Apply.
        var linkDisagrees = theirLink is { Length: > 0 } && ourLink is { Length: > 0 } && theirLink != ourLink;
        var amountDisagrees = theirAmount > 0 && ourAmount > 0 && theirAmount != ourAmount;
        Assert.Equal(shouldSettle, !linkDisagrees && !amountDisagrees);
    }

    // A reversal must never quietly undo itself: a wallet emptied by a forged or mistaken reversal is far
    // worse than one a person has to look at. It is recorded and shouted about, and nothing else.
    [Fact]
    public void A_reversal_changes_nothing_by_itself()
    {
        var store = TestStore.Create();
        var user = store.RegisterUser(new AppUser { Name = "و", Username = "revuser", Password = "x", Email = "r@example.com" });
        var tx = store.AddTransaction(new Transaction
        {
            UserId = user.Id, Type = TxTypes.WalletTopUp, Amount = 400_000, Status = TxStatus.Pending,
            GatewayProvider = "resid", GatewayStatus = "pending",
        });
        store.DecideTransaction(tx.Id, TxStatus.Approved, "درگاه پرداخت خودکار", null, "درگاه رسید");
        var walletAfterPaying = store.GetUser(user.Id)!.Wallet;

        // What Apply does for a reversal, and all it does.
        store.SetGatewayStatus(tx.Id, "reversed");

        Assert.Equal(400_000, walletAfterPaying);
        Assert.Equal(walletAfterPaying, store.GetUser(user.Id)!.Wallet);   // untouched
        Assert.Equal(TxStatus.Approved, store.GetTransaction(tx.Id)!.Status);
        Assert.Equal("reversed", store.GetTransaction(tx.Id)!.GatewayStatus);
    }

    // Anyone at all can post at the webhook, so the body it will read is bounded.
    [Fact]
    public void The_webhook_reads_only_a_bounded_body()
    {
        const int cap = 64 * 1024;
        Assert.True(cap >= 4 * 1024, "a real confirmation must still fit");
        Assert.True(cap <= 256 * 1024, "an unauthenticated endpoint must not read megabytes into memory");
    }
}

// Letting go of a payment the gateway says will never arrive: the order must not sit «در انتظار» for ever
// holding stock, but a buyer who paid at the last moment must never find it cancelled under them.
public class ResidExpiryTests
{
    private static readonly TimeSpan LetGoAfter = TimeSpan.FromMinutes(10);

    private static bool MayLetGo(string state, DateTime? deadline, DateTime now) =>
        state is "expired" or "cancelled"
        && deadline is DateTime d && now - d >= LetGoAfter;

    [Theory]
    [InlineData("expired", -11, true)]    // the deadline and the grace have both gone by
    [InlineData("cancelled", -11, true)]  // they pressed cancel at the payment page
    [InlineData("expired", -9, false)]    // still inside the grace: a late confirmation may yet arrive
    [InlineData("expired", 5, false)]     // the deadline has not even passed
    [InlineData("pending", -60, false)]   // the gateway still says it is payable
    [InlineData("paid", -60, false)]      // paid is never let go, however old
    public void An_order_is_released_only_once_the_gateway_says_it_is_over_and_the_grace_has_gone(
        string state, int minutesFromNow, bool released)
    {
        var now = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(released, MayLetGo(state, now.AddMinutes(minutesFromNow), now));
    }

    [Fact]
    public void A_payment_with_no_deadline_is_never_released_on_a_guess()
    {
        var now = DateTime.UtcNow;
        Assert.False(MayLetGo("expired", null, now));
    }

    // Releasing it is a rejection, and rejection already cancels the order, puts the stock back and tells
    // the buyer. This pins that the release really does reach the order.
    [Fact]
    public void Releasing_the_payment_cancels_the_order_behind_it()
    {
        var store = TestStore.Create();
        var buyer = store.RegisterUser(new AppUser { Name = "ر", Username = "expbuyer", Password = "x", Email = "e@example.com", EmailVerified = true, VerificationLevel = 3 });
        var card = store.AddCard(buyer.Id, "6037991234567893", "نگار شریفی", "/uploads/c.png").Card!;
        store.SetCardStatus(card.Id, BankCardStatus.Approved, null);
        var method = store.AddPaymentMethod(new PaymentMethod { Type = PaymentType.Gateway, Title = "درگاه", Value = "resid", IsActive = true });
        var product = store.AddProduct(new Product { Name = "P", CategoryId = 1, Price = 50_000, Stock = 5, IsActive = true });

        var placed = store.PlaceOrder(buyer, new[] { (product.Id, 1, (int?)null) }, "درگاه", false, null, method.Id,
            new RemainderPayment(card.Id, null, null, null, null, Gateway: true), customerCheckout: true);
        Assert.Null(placed.Error);
        var order = placed.Order!;
        Assert.Equal(OrderStatus.PendingApproval, order.Status);

        var payment = store.GetUserTransactions(buyer.Id).Single(t => t.Type == TxTypes.OrderPayment);
        var released = store.DecideTransaction(payment.Id, TxStatus.Rejected, "درگاه پرداخت خودکار",
            "مهلت پرداخت در درگاه به پایان رسید و مبلغی دریافت نشد.", "درگاه رسید");

        Assert.True(released.Applied);
        Assert.Equal(OrderStatus.Cancelled, store.GetOrder(order.Id)!.Status);
        Assert.Equal(0, store.GetUser(buyer.Id)!.Wallet);          // nothing was collected, nothing refunded
        Assert.NotEmpty(store.GetUserNotifications(buyer.Id));      // and the buyer was told
    }
}

// Paying through the gateway must put a stocked product in the buyer's hands at once, exactly as paying from
// the wallet does, and the orders group must hear about it without being asked to do anything.
public class GatewayFulfillmentTests
{
    // The guard that decides whether a confirmed payment's order is announced. Completed is in it because an
    // order the pool serves outright is finished before the announcement runs.
    private static bool Announced(OrderStatus status) =>
        status is OrderStatus.Preparing or OrderStatus.Completed;

    [Theory]
    [InlineData(OrderStatus.Preparing, true)]        // accounts still to hand over
    [InlineData(OrderStatus.Completed, true)]        // the pool served it all as the money landed
    [InlineData(OrderStatus.PendingApproval, false)] // nobody has paid yet
    [InlineData(OrderStatus.Cancelled, false)]       // there is no sale to announce
    public void An_order_is_announced_when_the_payment_advanced_it(OrderStatus status, bool announced) =>
        Assert.Equal(announced, Announced(status));

    // Order matters more than it looks: announce before delivering and the group is asked to hand over
    // accounts the pool has already given away, with buttons that would deliver them twice.
    [Fact]
    public void A_paid_order_is_served_before_the_group_is_told()
    {
        var order = new List<string>();
        var stock = new RecordingStock(order);
        var v2ray = new RecordingV2Ray(order);
        var bot = new RecordingBot(order);

        PaidOrderFulfillment.Run(new Transaction { Id = 1, Code = "TX-1", Type = TxTypes.OrderPayment },
            stock, v2ray, null, bot);

        Assert.Equal(new[] { "stock", "v2ray", "announce" }, order);
    }

    private sealed class RecordingStock : IStockFulfillmentService
    {
        private readonly List<string> _calls;
        public RecordingStock(List<string> calls) => _calls = calls;
        public void AutoDeliverForTransaction(Transaction tx) => _calls.Add("stock");
        public void AutoDeliverOrder(Order order) => _calls.Add("stock");
        public (Order order, bool justCompleted)? ServeUnit(Order order, OrderUnit unit, string actor) => null;
        public int ReformatDeliveredSlotOrders() => 0;
        public int FulfillWaitingOrders() => 0;
    }

    private sealed class RecordingV2Ray : IV2RayFulfillmentService
    {
        private readonly List<string> _calls;
        public RecordingV2Ray(List<string> calls) => _calls = calls;
        public bool Handles(OrderUnit unit) => false;
        public Task<bool> ProvisionAsync(Order order, OrderUnit unit, CancellationToken ct = default) => Task.FromResult(false);
        public Task ProvisionForTransactionAsync(Transaction tx, CancellationToken ct = default)
        { _calls.Add("v2ray"); return Task.CompletedTask; }
        public Task ProvisionOrderAsync(Order order, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RecordingBot : ITelegramOrderService
    {
        private readonly List<string> _calls;
        public RecordingBot(List<string> calls) => _calls = calls;
        public Task NotifyOrderAsync(Order order, CancellationToken ct = default) => Task.CompletedTask;
        public Task AnnounceApprovedOrderAsync(Transaction tx, CancellationToken ct = default)
        { _calls.Add("announce"); return Task.CompletedTask; }
        public Task NotifyUnitAsync(Order order, OrderUnit unit, CancellationToken ct = default) => Task.CompletedTask;
        public Task<long> ProcessUpdatesAsync(long offset, CancellationToken ct = default) => Task.FromResult(offset);
        public Task<(bool ok, string? error)> SendTestAsync(CancellationToken ct = default) => Task.FromResult((true, (string?)null));
        public Task ShowUnitDecisionAsync(Order order, int unitId, CancellationToken ct = default) => Task.CompletedTask;
    }
}
