using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Xunit;

namespace Phonix.Api.Tests;

// The panel's targeted broadcast as staff actually calls it. The refusals matter more than the happy path
// here: everything this endpoint accepts is multiplied by the size of the customer base.
[Collection("api")]
public class BroadcastEndpointTests : IClassFixture<PhonixAppFactory>
{
    private readonly HttpClient _client;
    public BroadcastEndpointTests(PhonixAppFactory factory) => _client = factory.CreateClient();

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

    private static object Message(object audience, object channels, string? title = "خبر مهم", string? link = null) =>
        new { audience, channels, title, body = "این یک اطلاع‌رسانی آزمایشی است.", link };

    private static object Everyone => new { segment = "All" };
    private static object BellOnly => new { notification = true, email = false, ticket = false };

    [Fact]
    public async Task A_customer_cannot_write_to_the_whole_shop()
    {
        var customer = await TokenAsync("negar", admin: false);
        var res = await SendAsync(HttpMethod.Post, "/api/broadcast", customer, Message(Everyone, BellOnly));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task A_message_with_no_way_to_reach_anyone_is_refused()
    {
        var admin = await TokenAsync("reza", admin: true);
        var res = await SendAsync(HttpMethod.Post, "/api/broadcast", admin,
            Message(Everyone, new { notification = false, email = false, ticket = false }));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task An_empty_title_or_body_is_refused()
    {
        var admin = await TokenAsync("reza", admin: true);
        var noTitle = await SendAsync(HttpMethod.Post, "/api/broadcast", admin, Message(Everyone, BellOnly, title: "   "));
        Assert.Equal(HttpStatusCode.BadRequest, noTitle.StatusCode);

        var noBody = await SendAsync(HttpMethod.Post, "/api/broadcast", admin,
            new { audience = Everyone, channels = BellOnly, title = "خبر", body = "  " });
        Assert.Equal(HttpStatusCode.BadRequest, noBody.StatusCode);
    }

    // The link becomes an href in every reached customer's bell at once.
    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://evil.example.com")]
    [InlineData("//evil.example.com")]
    public async Task A_link_that_leaves_the_site_is_refused(string link)
    {
        var admin = await TokenAsync("reza", admin: true);
        var res = await SendAsync(HttpMethod.Post, "/api/broadcast", admin, Message(Everyone, BellOnly, link: link));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task A_choice_that_reaches_nobody_is_refused_rather_than_reported_as_sent()
    {
        var admin = await TokenAsync("reza", admin: true);
        var res = await SendAsync(HttpMethod.Post, "/api/broadcast", admin,
            Message(new { segment = "Tagged", tags = new[] { "برچسبی-که-وجود-ندارد" } }, BellOnly));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task Staff_can_see_how_many_people_a_choice_reaches_before_sending()
    {
        var admin = await TokenAsync("reza", admin: true);
        var res = await SendAsync(HttpMethod.Post, "/api/broadcast/preview", admin, Everyone);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var preview = await res.Content.ReadFromJsonAsync<Preview>();
        Assert.True(preview!.Total > 0);
        Assert.True(preview.Emailable <= preview.Total);
        Assert.True(preview.Sample.Count <= 12);
    }

    [Fact]
    public async Task A_message_to_one_picked_customer_lands_in_their_bell_and_nowhere_else()
    {
        var admin = await TokenAsync("reza", admin: true);
        var customer = await TokenAsync("negar", admin: false);
        var me = await SendAsync(HttpMethod.Get, "/api/account/me", customer);
        var id = (await me.Content.ReadFromJsonAsync<Me>())!.Id;

        var before = await SendAsync(HttpMethod.Get, "/api/notifications", customer);
        var beforeCount = (await before.Content.ReadFromJsonAsync<List<Note>>())!.Count;

        var res = await SendAsync(HttpMethod.Post, "/api/broadcast", admin,
            Message(new { segment = "Picked", userIds = new[] { id } }, BellOnly, title: "فقط برای شما"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var sent = await res.Content.ReadFromJsonAsync<SendResult>();
        Assert.Equal(1, sent!.Total);
        Assert.Equal(1, sent.Notified);
        Assert.Equal(0, sent.Ticketed);
        Assert.Equal(0, sent.EmailQueued);

        var after = await SendAsync(HttpMethod.Get, "/api/notifications", customer);
        var notes = await after.Content.ReadFromJsonAsync<List<Note>>();
        Assert.Equal(beforeCount + 1, notes!.Count);
        Assert.Contains(notes, n => n.Title == "فقط برای شما");
    }

    [Fact]
    public async Task The_ticket_channel_opens_a_real_thread_in_the_customers_account()
    {
        var admin = await TokenAsync("reza", admin: true);
        var customer = await TokenAsync("negar", admin: false);
        var me = await SendAsync(HttpMethod.Get, "/api/account/me", customer);
        var id = (await me.Content.ReadFromJsonAsync<Me>())!.Id;

        var res = await SendAsync(HttpMethod.Post, "/api/broadcast", admin,
            Message(new { segment = "Picked", userIds = new[] { id } },
                new { notification = false, email = false, ticket = true }, title: "تمدید سرویس شما"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(1, (await res.Content.ReadFromJsonAsync<SendResult>())!.Ticketed);

        var tickets = await SendAsync(HttpMethod.Get, $"/api/tickets/user/{id}", customer);
        var list = await tickets.Content.ReadFromJsonAsync<List<TicketRow>>();
        Assert.Contains(list!, t => t.Subject == "تمدید سرویس شما");
    }

    private record Login(string? Token);
    private record Preview(int Total, int Emailable, List<Person> Sample);
    private record Person(int Id, string Name, string Email, bool CanEmail);
    private record SendResult(int Total, int Notified, int Ticketed, int EmailQueued);
    private record Note(int Id, string Title);
    private record Me(int Id);
    private record TicketRow(int Id, string Subject);
}
