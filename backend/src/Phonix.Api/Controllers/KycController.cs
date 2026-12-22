using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Security;
using Phonix.Api.Services;

namespace Phonix.Api.Controllers;

public record KycInput(string FullName, string NationalId, string BirthDate, string CardImage, string SelfieImage);
public record KycActionInput(string? Note);

[ApiController]
[Route("api/kyc")]
[Authorize]
public class KycController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly IFileStorageService _files;
    private readonly IUserMailer _mailer;
    private readonly ITelegramReceiptService _bot;

    public KycController(IDataStore store, IFileStorageService files, IUserMailer mailer, ITelegramReceiptService bot)
    {
        _store = store;
        _files = files;
        _mailer = mailer;
        _bot = bot;
    }

    // Uploads a KYC image to protected storage (outside the web root) and returns its opaque id; the client
    // then submits that id as CardImage/SelfieImage. The owner is taken from the session, never the client.
    [HttpPost("upload")]
    [RequestSizeLimit(8_000_000)]
    public async Task<ActionResult<FileUploadResult>> Upload(IFormFile? file)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        var result = await _files.SaveAsync(userId, "kyc", file);
        if (result.Error is not null) return BadRequest(result.Error);
        return new FileUploadResult(result.Id!);
    }

    // Streams a stored KYC image. The owner is encoded in the id; a customer may only read their own files,
    // staff may read anyone's — otherwise 403. The raw file is never reachable by URL any other way.
    [HttpGet("download/{id}")]
    public IActionResult Download(string id)
    {
        if (_files.OwnerOf(id) is not int ownerId) return BadRequest("شناسه فایل نامعتبر است.");
        // Staff need the KYC section specifically — a national ID card and a selfie are not something every
        // Support account should be able to pull up just for holding some unrelated permission.
        if (!this.OwnsOrSectionStaff(_store, ownerId, "kyc")) return Forbid();
        var stored = _files.Open("kyc", id);
        if (stored is null) return NotFound();
        return File(stored.Content, stored.ContentType);
    }

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("kyc")]
    [HttpGet]
    public IEnumerable<KycRequest> Get([FromQuery] KycStatus? status) => _store.GetAllKyc(status);

    [HttpGet("user/{userId:int}")]
    public ActionResult<KycRequest?> GetForUser(int userId)
    {
        // Carries the full name, national id and birth date — same tier as the images above.
        if (!this.OwnsOrSectionStaff(_store, userId, "kyc")) return Forbid();
        return _store.GetKycForUser(userId);
    }

    [HttpPost]
    public ActionResult<KycRequest> Submit(KycInput input)
    {
        if (this.CurrentUserId() is not int userId) return Unauthorized();
        // national-ID KYC is the level-2 step; it requires level 1 (an approved bank card) first.
        var current = _store.GetUser(userId);
        if (current is null) return Unauthorized();
        if (current.VerificationLevel < 1)
            return BadRequest("برای احراز هویت سطح ۲ ابتدا باید کارت بانکی شما ثبت و تأیید شود (سطح ۱).");
        if (string.IsNullOrWhiteSpace(input.FullName) || string.IsNullOrWhiteSpace(input.NationalId))
            return BadRequest("نام کامل و کد ملی الزامی است.");
        if (!InputValidation.IsValidNationalId(input.NationalId))
            return BadRequest("کد ملی واردشده معتبر نیست.");
        // The images are submitted as ids the client got back from Upload above, and the id encodes its
        // owner — so accept only ids this user actually uploaded. Otherwise the submission is a way to
        // attach someone else's stored document to your own KYC record (and to have it re-served to you
        // through the download endpoint, which authorizes on the id's owner, not on the record).
        //
        // The selfie is optional (the form says so), so an empty one is fine — but one that IS sent must be the
        // user's own like the card image. Requiring it here turned a skipped selfie into "invalid images".
        if (_files.OwnerOf(input.CardImage ?? "") != userId)
            return BadRequest("تصویر کارت ملی معتبر نیست. دوباره بارگذاری کنید.");
        if (!string.IsNullOrWhiteSpace(input.SelfieImage) && _files.OwnerOf(input.SelfieImage) != userId)
            return BadRequest("عکس سلفی معتبر نیست. دوباره بارگذاری کنید.");
        var kyc = _store.SubmitKyc(new KycRequest
        {
            UserId = userId,
            FullName = input.FullName,
            NationalId = input.NationalId,
            BirthDate = input.BirthDate,
            CardImage = input.CardImage!,   // checked above: it is this user's own upload
            SelfieImage = input.SelfieImage ?? "",
        });
        // To the receipt bot's chat for a one-tap decision (no-op when the bot isn't set up).
        if (kyc.Status == KycStatus.Pending) _ = _bot.NotifyKycAsync(kyc);
        return kyc;
    }

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("kyc")]
    [HttpPost("{id:int}/approve")]
    public ActionResult<KycRequest> Approve(int id) => Decide(id, KycStatus.Approved, null);

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("kyc")]
    [HttpPost("{id:int}/reject")]
    public ActionResult<KycRequest> Reject(int id, KycActionInput? input) => Decide(id, KycStatus.Rejected, input?.Note);

    // Undoes an approval, and the "تأیید" the panel offers on a rejected request. Approve/Reject above touch
    // a Pending request only — correctly, so the panel and the bot can never both decide one — which left an
    // identity decided in error with no way back from this page, under a button that only ever returned a
    // conflict. These two are the deliberate correction, refused on anything not already decided.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("kyc")]
    [HttpPost("{id:int}/revoke")]
    public ActionResult<KycRequest> Revoke(int id, KycActionInput? input)
    {
        var note = string.IsNullOrWhiteSpace(input?.Note) ? "تأیید احراز هویت پس از بررسی مجدد لغو شد." : input!.Note!.Trim();
        return Override(id, KycStatus.Rejected, note, "فقط یک درخواست تأییدشده را می‌توان لغو کرد.");
    }

    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("kyc")]
    [HttpPost("{id:int}/reapprove")]
    public ActionResult<KycRequest> Reapprove(int id)
        => Override(id, KycStatus.Approved, null, "فقط یک درخواست ردشده را می‌توان دوباره تأیید کرد.");

    private ActionResult<KycRequest> Override(int id, KycStatus status, string? note, string refusal)
    {
        var decision = _store.OverrideKyc(id, status, note, DecisionVia.Site, User.Identity?.Name);
        if (decision.Item is not { } kyc) return NotFound();
        if (!decision.Applied) return Conflict(refusal);
        _ = _mailer.KycDecidedAsync(kyc);
        _ = _bot.ShowKycDecisionAsync(kyc);
        return kyc;
    }

    // Removes the record entirely, so the user submits level 2 from scratch. An approved record loses the
    // user their level 2 on the way out — see DeleteKyc.
    [Authorize(Roles = AuthExtensions.StaffRoles)]
    [AdminPermission("kyc")]
    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id) => _store.DeleteKyc(id) ? NoContent() : NotFound();

    // Applies the decision and tells the owner. Only a Pending request can be decided, here or in the receipt bot —
    // whichever comes first; one already decided is refused with where it was decided.
    private ActionResult<KycRequest> Decide(int id, KycStatus status, string? note)
    {
        var decision = _store.DecideKyc(id, status, note, DecisionVia.Site, User.Identity?.Name);
        if (decision.Item is not { } kyc) return NotFound();
        if (!decision.Applied)
            return Conflict(DecisionVia.AlreadyDecided("درخواست احراز هویت", DecisionVia.Outcome(kyc.Status),
                DecisionVia.Describe(kyc.DecidedVia, kyc.DecidedBy)));
        _ = _mailer.KycDecidedAsync(kyc);
        _ = _bot.ShowKycDecisionAsync(kyc);
        return kyc;
    }
}
