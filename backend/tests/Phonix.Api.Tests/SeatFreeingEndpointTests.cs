using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Xunit;

namespace Phonix.Api.Tests;

// The two new panel actions over HTTP, as staff and the owner actually make them: freeing seats that were
// handed over (which costs a customer something, so it carries a reason), and deleting an order (which erases
// a sale, so it is the owner's alone — no owner is configured in tests, which is exactly the shut door the
// gate is supposed to be).
[Collection("api")]
public class SeatFreeingEndpointTests : IClassFixture<PhonixAppFactory>
{
    private readonly HttpClient _client;
    public SeatFreeingEndpointTests(PhonixAppFactory factory) => _client = factory.CreateClient();

    private async Task<string> TokenAsync(string identifier, bool admin)
    {
        var res = await _client.PostAsJsonAsync("/api/auth/login", new { identifier, password = "1234", admin });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<Login>())!.Token!;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string token, object? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = JsonContent.Create(body);
        return await _client.SendAsync(req);
    }

    [Fact]
    public async Task Freeing_seats_without_a_reason_is_refused()
    {
        var admin = await TokenAsync("reza", admin: true);
        var created = await SendAsync(HttpMethod.Post, "/api/stock/accounts", admin, new
        {
            productId = 1, username = "free-noreason@mail.com", password = "p@ss",
            plan = "Premium", planType = "", capacity = 2, months = 3,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var account = (await created.Content.ReadFromJsonAsync<AccountRow>())!;

        var res = await SendAsync(HttpMethod.Post, $"/api/stock/accounts/{account.Id}/slots/free", admin,
            new { slotIds = account.Slots.Select(s => s.Id).ToArray(), reason = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Freeing_seats_on_an_account_that_is_not_there_is_a_not_found()
    {
        var admin = await TokenAsync("reza", admin: true);
        var res = await SendAsync(HttpMethod.Post, "/api/stock/accounts/99999/slots/free", admin,
            new { slotIds = new[] { 1 }, reason = "پایان اشتراک" });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task A_customer_cannot_free_seats()
    {
        var user = await TokenAsync("negar", admin: false);
        var res = await SendAsync(HttpMethod.Post, "/api/stock/accounts/1/slots/free", user,
            new { slotIds = new[] { 1 }, reason = "پایان اشتراک" });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    // Deleting an order erases a sale. An ordinary admin authenticates fine and is still refused — and with
    // no owner configured (the default everywhere but production) that door is shut to everyone.
    [Fact]
    public async Task Deleting_an_order_is_closed_to_anyone_but_the_owner()
    {
        var admin = await TokenAsync("reza", admin: true);
        var orders = await SendAsync(HttpMethod.Get, "/api/orders", admin);
        Assert.Equal(HttpStatusCode.OK, orders.StatusCode);
        var any = (await orders.Content.ReadFromJsonAsync<List<OrderRow>>())!.First();

        var res = await SendAsync(HttpMethod.Delete, $"/api/orders/{any.Id}", admin);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);

        // And it is still there.
        var still = await SendAsync(HttpMethod.Get, $"/api/orders/{any.Id}", admin);
        Assert.Equal(HttpStatusCode.OK, still.StatusCode);
    }

    [Fact]
    public async Task A_customer_cannot_delete_an_order_either()
    {
        var user = await TokenAsync("negar", admin: false);
        var res = await SendAsync(HttpMethod.Delete, "/api/orders/1", user);
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    private record Login(string? Token);
    private record SlotRow(int Id, string Label);
    private record AccountRow(int Id, List<SlotRow> Slots);
    private record OrderRow(int Id);
}
