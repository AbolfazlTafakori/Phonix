using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Phonix.Api.Models;
using Xunit;

namespace Phonix.Api.Tests;

// Opening a ticket on a customer's behalf from the panel. The composer asks for the customer's username and
// looks them up with the same search the users page uses — which did not look at the username at all, so the
// lookup came back empty and staff could never send a ticket to anyone whose handle was not also in their
// name or e-mail. Seed ref: negar = customer, reza = admin.
public class AdminTicketComposerTests
{
    [Fact]
    public void A_customer_is_found_by_their_username()
    {
        var store = TestStore.Create();
        // Put the handle out of reach of every other searched field, which is the real case: an account whose
        // display name is Persian and whose e-mail is nothing like the username.
        Assert.True(store.UpdateUser(6, u => { u.Email = "n.sh.1372@mail.test"; u.Name = "نگار شریفی"; }));

        var found = store.GetUsers("negar");

        Assert.Contains(found, u => u.Id == 6);
    }

    [Fact]
    public void The_other_ways_the_panel_identifies_a_customer_still_match()
    {
        var store = TestStore.Create();
        Assert.Contains(store.GetUsers("نگار"), u => u.Id == 6);          // name
        Assert.Contains(store.GetUsers(store.GetUser(6)!.Code), u => u.Id == 6);   // customer code
        Assert.Contains(store.GetUsers("negar@example.com"), u => u.Id == 6);
        Assert.Empty(store.GetUsers("nobody-by-this-handle"));
    }
}

// The same thing over HTTP: the panel's two calls, the search and the ticket, as staff actually make them.
[Collection("api")]
public class AdminTicketComposerEndpointTests : IClassFixture<PhonixAppFactory>
{
    private readonly HttpClient _client;
    public AdminTicketComposerEndpointTests(PhonixAppFactory factory) => _client = factory.CreateClient();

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
    public async Task Staff_look_a_customer_up_by_username_and_open_a_ticket_for_them()
    {
        var admin = await TokenAsync("reza", admin: true);

        var search = await SendAsync(HttpMethod.Get, "/api/users?search=negar", admin);
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var match = (await search.Content.ReadFromJsonAsync<List<UserRow>>())!
            .FirstOrDefault(u => u.Username == "negar");
        Assert.NotNull(match);

        var created = await SendAsync(HttpMethod.Post, "/api/tickets/admin", admin,
            new { userId = match!.Id, subject = "درباره سفارش شما", department = "فنی", body = "سلام، لطفاً بررسی کنید." });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var ticket = (await created.Content.ReadFromJsonAsync<TicketRow>())!;
        Assert.Equal(match.Id, ticket.UserId);

        // It has to show up in the customer's own account, which is the whole point of opening it for them.
        var mine = await SendAsync(HttpMethod.Get, $"/api/tickets/user/{match.Id}", await TokenAsync("negar", admin: false));
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        Assert.Contains((await mine.Content.ReadFromJsonAsync<List<TicketRow>>())!, t => t.Id == ticket.Id);
    }

    [Fact]
    public async Task A_customer_cannot_open_a_ticket_in_someone_elses_name()
    {
        var user = await TokenAsync("negar", admin: false);
        var res = await SendAsync(HttpMethod.Post, "/api/tickets/admin", user,
            new { userId = 1, subject = "جعلی", department = "فنی", body = "..." });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task A_ticket_for_an_unknown_customer_is_refused()
    {
        var admin = await TokenAsync("reza", admin: true);
        var res = await SendAsync(HttpMethod.Post, "/api/tickets/admin", admin,
            new { userId = 99999, subject = "x", department = "فنی", body = "y" });
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    private record Login(string? Token);
    private record UserRow(int Id, string Username);
    private record TicketRow(int Id, int UserId);
}
