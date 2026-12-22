using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Xunit;

namespace Phonix.Api.Tests;

// End-to-end cover for the identity corrections, over HTTP: editing a rejected bank card, and undoing a
// level-2 decision from the panel. These run through real authorization, model binding and file ownership,
// which the store-level tests deliberately do not. Seed ref: reza = admin, negar = level 0.
[Collection("api")]
public class CardAndKycEndpointTests : IClassFixture<PhonixAppFactory>
{
    private readonly HttpClient _client;
    public CardAndKycEndpointTests(PhonixAppFactory factory) => _client = factory.CreateClient();

    // 1x1 PNG: the smallest thing the uploader will re-encode and keep.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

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

    private Task<string> UploadCardPhotoAsync(string token) => UploadAsync(token, "/api/cards/upload");

    private async Task<int> LevelAsync(string token)
    {
        var res = await SendAsync(HttpMethod.Get, "/api/account/me", token);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<Me>())!.VerificationLevel;
    }

    private async Task<string> UploadAsync(string token, string url)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Png);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "card.png");
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var res = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return (await res.Content.ReadFromJsonAsync<Upload>())!.Id!;
    }

    [Fact]
    public async Task A_customer_corrects_their_rejected_card_over_http()
    {
        var user = await TokenAsync("negar", admin: false);
        var admin = await TokenAsync("reza", admin: true);
        var image = await UploadCardPhotoAsync(user);

        var added = await SendAsync(HttpMethod.Post, "/api/cards", user,
            new { cardNumber = "6037991234567893", holderName = "نگار شریفی", cardImage = image });
        Assert.Equal(HttpStatusCode.OK, added.StatusCode);
        var card = (await added.Content.ReadFromJsonAsync<Card>())!;

        // While it is pending there is nothing to correct.
        var early = await SendAsync(HttpMethod.Put, $"/api/cards/{card.Id}", user,
            new { cardNumber = "6037991234567893", holderName = "نگار شریفی", cardImage = image });
        Assert.Equal(HttpStatusCode.BadRequest, early.StatusCode);

        var rejected = await SendAsync(HttpMethod.Post, $"/api/cards/{card.Id}/reject", admin, new { note = "عکس خوانا نیست" });
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);

        // A Latin name is refused even now.
        var latin = await SendAsync(HttpMethod.Put, $"/api/cards/{card.Id}", user,
            new { cardNumber = "6037991234567893", holderName = "Negar", cardImage = image });
        Assert.Equal(HttpStatusCode.BadRequest, latin.StatusCode);

        // Keeping the photo already on the card is allowed: correcting the name is not an upload.
        var fixedCard = await SendAsync(HttpMethod.Put, $"/api/cards/{card.Id}", user,
            new { cardNumber = "6037991234567893", holderName = "نگار شریفی‌زاده", cardImage = image });
        Assert.Equal(HttpStatusCode.OK, fixedCard.StatusCode);
        var updated = (await fixedCard.Content.ReadFromJsonAsync<Card>())!;
        Assert.Equal("Pending", updated.Status);
        Assert.Equal("نگار شریفی‌زاده", updated.HolderName);
        Assert.Equal(card.Id, updated.Id);

        // Nobody else's card is editable, whatever is sent.
        var otherUser = await TokenAsync("ali", admin: false);
        var stolen = await SendAsync(HttpMethod.Put, $"/api/cards/{card.Id}", otherUser,
            new { cardNumber = "6037991234567893", holderName = "علی محمدی", cardImage = image });
        Assert.Equal(HttpStatusCode.BadRequest, stolen.StatusCode);
    }

    [Fact]
    public async Task Staff_undo_a_level_two_decision_and_can_delete_the_request()
    {
        var user = await TokenAsync("negar", admin: false);
        var admin = await TokenAsync("reza", admin: true);

        // Level 2 is only reachable through level 1, so the card comes first — the same road a real customer
        // takes, which is the point of driving this over HTTP.
        var cardImage = await UploadCardPhotoAsync(user);
        // A number of its own: the two tests in this class share one application, so the card the other one
        // registers for this user is already on record.
        var added = await SendAsync(HttpMethod.Post, "/api/cards", user,
            new { cardNumber = "5892101234567895", holderName = "نگار شریفی", cardImage });
        var card = (await added.Content.ReadFromJsonAsync<Card>())!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/cards/{card.Id}/approve", admin)).StatusCode);

        var docImage = await UploadAsync(user, "/api/kyc/upload");
        var submitted = await SendAsync(HttpMethod.Post, "/api/kyc", user,
            new { fullName = "نگار شریفی", nationalId = "0084575948", birthDate = "1370/01/01", cardImage = docImage, selfieImage = "" });
        Assert.Equal(HttpStatusCode.OK, submitted.StatusCode);
        var kyc = (await submitted.Content.ReadFromJsonAsync<Kyc>())!;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, $"/api/kyc/{kyc.Id}/approve", admin)).StatusCode);
        Assert.Equal(2, await LevelAsync(user));

        // What the panel could not do before: undo an approval, and put the user back where they were.
        var revoked = await SendAsync(HttpMethod.Post, $"/api/kyc/{kyc.Id}/revoke", admin, new { note = "اشتباه تأیید شد" });
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        Assert.Equal("Rejected", (await revoked.Content.ReadFromJsonAsync<Kyc>())!.Status);
        Assert.Equal(1, await LevelAsync(user));   // the approved card still backs level 1

        // Revoking twice is refused rather than dropping the user a second time.
        var again = await SendAsync(HttpMethod.Post, $"/api/kyc/{kyc.Id}/revoke", admin, new { note = (string?)null });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);

        var reapproved = await SendAsync(HttpMethod.Post, $"/api/kyc/{kyc.Id}/reapprove", admin);
        Assert.Equal(HttpStatusCode.OK, reapproved.StatusCode);
        Assert.Equal("Approved", (await reapproved.Content.ReadFromJsonAsync<Kyc>())!.Status);
        Assert.Equal(2, await LevelAsync(user));

        var deleted = await SendAsync(HttpMethod.Delete, $"/api/kyc/{kyc.Id}", admin);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(1, await LevelAsync(user));   // deleting the evidence cannot leave the level standing
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(HttpMethod.Delete, $"/api/kyc/{kyc.Id}", admin)).StatusCode);
    }

    [Fact]
    public async Task A_customer_cannot_revoke_or_delete_an_identity()
    {
        var user = await TokenAsync("negar", admin: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Post, "/api/kyc/1/revoke", user, new { note = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(HttpMethod.Delete, "/api/kyc/1", user)).StatusCode);
    }

    private record Login(string? Token);
    private record Upload(string? Id);
    private record Card(int Id, string Status, string HolderName);
    private record Kyc(int Id, string Status);
    private record Me(int VerificationLevel);
}
