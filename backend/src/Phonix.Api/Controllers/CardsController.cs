using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Security;
using Phonix.Api.Services;

namespace Phonix.Api.Controllers;

public record AddCardInput(string CardNumber, string HolderName, string CardImage);
public record CardActionInput(string? Note);

[ApiController]
[Route("api/cards")]
[Authorize]
public class CardsController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly IFileStorageService _files;
    private readonly IUserMailer _mailer;
    private readonly ITelegramReceiptService _bot;

    public CardsController(IDataStore store, IFileStorageService files, IUserMailer mailer, ITelegramReceiptService bot)
    {
        _store = store;
        _files = files;
        _mailer = mailer;
        _bot = bot;
    }

    // Uploads a bank-card photo to protected storage and returns its opaque id; the client submits that id
    // as CardImage when registering the card. Owner is taken from the session, never the client.
    [HttpPost("upload")]
    [RequestSizeLimit(8_000_000)]
    public async Task<ActionResult<FileUploadResult>> Upload(IFormFile? file)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        var result = await _files.SaveAsync(userId, "cards", file);
        if (result.Error is not null) return BadRequest(result.Error);
        return new FileUploadResult(result.Id!);
    }

    // Streams a stored card photo. Owner is encoded in the id; a customer may only read their own, staff
    // may read anyone's — otherwise 403.
    [HttpGet("download/{id}")]
    public IActionResult Download(string id)
    {
        if (_files.OwnerOf(id) is not int ownerId) return BadRequest("شناسه فایل نامعتبر است.");
        // Staff need the cards section specifically: a photo of someone's bank card is not general-purpose
        // support material.
        if (!this.OwnsOrSectionStaff(_store, ownerId, "cards")) return Forbid();
        var stored = _files.Open("cards", id);
        if (stored is null) return NotFound();
        return File(stored.Content, stored.ContentType);
    }

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("cards")]
    [HttpGet]
    public IEnumerable<BankCard> Get([FromQuery] BankCardStatus? status) => _store.GetAllCards(status);

    [HttpGet("user/{userId:int}")]
    public ActionResult<IEnumerable<BankCard>> ForUser(int userId)
    {
        if (!this.OwnsOrSectionStaff(_store, userId, "cards")) return Forbid();
        return Ok(_store.GetUserCards(userId));
    }

    // Registers a card for the authenticated user. Requires an approved KYC (enforced in the store) and
    // the holder name is copied from it — a customer can never register a card in someone else's name.
    [HttpPost]
    public ActionResult<BankCard> Add(AddCardInput input)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        // Same rule as KYC: the photo must be one this user uploaded, not any id they happen to name.
        if (_files.OwnerOf(input.CardImage ?? "") != userId)
            return BadRequest("تصویر کارت نامعتبر است. دوباره بارگذاری کنید.");
        var result = _store.AddCard(userId, input.CardNumber ?? "", input.HolderName ?? "", input.CardImage ?? "");
        if (result.Error is not null) return BadRequest(result.Error);
        // To the receipt bot's chat for a one-tap decision (no-op when the bot isn't set up).
        if (result.Card!.Status == BankCardStatus.Pending) _ = _bot.NotifyCardAsync(result.Card);
        return result.Card!;
    }

    // Corrects a card of the user's own after it was turned down, instead of making them register a second
    // one and leaving staff to work out which is current. The store allows this only while the card is
    // rejected, and sends it back to Pending — so the review the bot and the panel share starts afresh.
    [HttpPut("{id:int}")]
    public ActionResult<BankCard> Update(int id, AddCardInput input)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        // Same rule as Add: a photo sent with the correction must be one this user uploaded. Keeping the
        // card's existing photo is not an upload at all, and an older card may store it in a form that
        // carries no owner — so the value already on the card is let through unchanged, and correcting only
        // the name never turns into "re-upload the photo". The card itself is still the user's own: the
        // store refuses one that is not, whatever image id was named here.
        var current = _store.GetCard(id);
        var keepsCurrentImage = current is not null && current.CardImage == (input.CardImage ?? "");
        if (!keepsCurrentImage && _files.OwnerOf(input.CardImage ?? "") != userId)
            return BadRequest("تصویر کارت نامعتبر است. دوباره بارگذاری کنید.");
        var result = _store.UpdateCard(userId, id, input.CardNumber ?? "", input.HolderName ?? "", input.CardImage ?? "");
        if (result.Error is not null) return BadRequest(result.Error);
        _ = _bot.NotifyCardAsync(result.Card!);
        return result.Card!;
    }

    // Only staff can delete a card. A user may register a card but cannot remove it themselves — once
    // submitted it stays on record for the support team to verify or revoke.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("cards")]
    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id)
    {
        if (_store.GetCard(id) is null) return NotFound();
        return _store.DeleteCard(id) ? NoContent() : NotFound();
    }

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("cards")]
    [HttpPost("{id:int}/approve")]
    public ActionResult<BankCard> Approve(int id) => Decide(id, BankCardStatus.Approved, null);

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("cards")]
    [HttpPost("{id:int}/reject")]
    public ActionResult<BankCard> Reject(int id, CardActionInput? input) => Decide(id, BankCardStatus.Rejected, input?.Note);

    // Applies the decision and tells the owner. Only a Pending card can be decided, here or in the receipt bot —
    // whichever comes first; one already decided is refused with where it was decided.
    private ActionResult<BankCard> Decide(int id, BankCardStatus status, string? note)
    {
        var decision = _store.DecideCard(id, status, note, DecisionVia.Site, User.Identity?.Name);
        if (decision.Item is not { } card) return NotFound();
        if (!decision.Applied)
            return Conflict(DecisionVia.AlreadyDecided("کارت بانکی", DecisionVia.Outcome(card.Status),
                DecisionVia.Describe(card.DecidedVia, card.DecidedBy)));
        _ = _mailer.CardDecidedAsync(card);
        _ = _bot.ShowCardDecisionAsync(card);
        return card;
    }
}
