using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Phonix.Api.Data;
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
