using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Security;

namespace Phonix.Api.Controllers;

// Who it goes to. Tags only matter for the "tagged" segment and UserIds only for "picked"; sending both is
// harmless, the segment decides which is read.
public record BroadcastAudienceInput(BroadcastSegment Segment, List<string>? Tags, List<int>? UserIds);

// What carries it. At least one has to be on, or the message is written and goes nowhere.
public record BroadcastChannelsInput(bool Notification, bool Email, bool Ticket);

public record BroadcastInput(BroadcastAudienceInput Audience, BroadcastChannelsInput Channels,
    string Title, string Body, string? Link, string? TicketDepartment, TicketPriority? TicketPriority);

// What staff is told before they send: how many people the choice reaches, and how many of them each
// channel can actually carry the message to.
public record BroadcastPreviewDto(int Total, int Emailable, IReadOnlyList<BroadcastPersonDto> Sample);
public record BroadcastPersonDto(int Id, string Name, string Email, bool CanEmail);

// One message, written once, to a chosen group of customers, through the channels staff ticks: the bell,
// their mailbox, a support ticket, or all three.
//
// It has a section of its own rather than riding on the notifications permission: this one click can write
// to every customer at once, through their mailbox as well as the bell, so granting it is its own decision.
// The send runs in the background: the bell and the tickets are written immediately, mail is paced —
// minutes for a large list — so the request can't be left hanging on the mail host.
[ApiController]
[Route("api/broadcast")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("broadcast")]
public class BroadcastController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly Services.IUserMailer _mailer;
    private readonly ILogger<BroadcastController> _logger;

    public BroadcastController(IDataStore store, Services.IUserMailer mailer, ILogger<BroadcastController> logger)
    {
        _store = store;
        _mailer = mailer;
        _logger = logger;
    }

    // Every label in use, so the panel can offer what the shop already invented instead of asking staff to
    // remember how they spelled it last time.
    [HttpGet("tags")]
    public IEnumerable<string> Tags() =>
        _store.GetUsers().SelectMany(u => u.Tags)
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key)
            .Select(g => g.First());

    [HttpPost("preview")]
    public BroadcastPreviewDto Preview(BroadcastAudienceInput input)
    {
        var people = Audience(input);
        return new BroadcastPreviewDto(
            people.Count,
            people.Count(BroadcastRules.CanEmail),
            people.Take(12).Select(u => new BroadcastPersonDto(u.Id,
                string.IsNullOrWhiteSpace(u.Name) ? u.Username : u.Name, u.Email, BroadcastRules.CanEmail(u))).ToList());
    }

    [HttpPost]
    public ActionResult<object> Send(BroadcastInput input)
    {
        var title = (input.Title ?? "").Trim();
        var body = (input.Body ?? "").Trim();
        if (title.Length == 0) return BadRequest("عنوان پیام الزامی است.");
        if (body.Length == 0) return BadRequest("متن پیام الزامی است.");
        var channels = input.Channels ?? new BroadcastChannelsInput(true, false, false);
        if (!channels.Notification && !channels.Email && !channels.Ticket)
            return BadRequest("حداقل یک روش ارسال را انتخاب کنید: اعلان، ایمیل یا تیکت.");

        // Same rule as a single notification: this becomes an href in the customer's bell, so only an in-app
        // destination is accepted. A broadcast is exactly where a "javascript:" link would do the most harm.
        var link = string.IsNullOrWhiteSpace(input.Link) ? null : input.Link.Trim();
        if (link is not null && (!link.StartsWith('/') || link.StartsWith("//", StringComparison.Ordinal)))
            return BadRequest("لینک باید یک مسیر داخلی سایت باشد (با / شروع شود).");

        var people = Audience(input.Audience);
        if (people.Count == 0) return BadRequest("هیچ کاربری با این انتخاب پیدا نشد.");

        var notified = 0;
        var ticketed = 0;
        if (channels.Notification)
            foreach (var u in people)
            {
                _store.AddNotification(u.Id, title, body, link);
                notified++;
            }

        if (channels.Ticket)
        {
            var department = string.IsNullOrWhiteSpace(input.TicketDepartment) ? "اطلاع‌رسانی" : input.TicketDepartment!.Trim();
            foreach (var u in people)
            {
                var name = string.IsNullOrWhiteSpace(u.Name) ? u.Username : u.Name;
                _store.CreateTicketForUser(u.Id, name, title, department, body, "پشتیبانی فونیکس",
                    input.TicketPriority ?? Models.TicketPriority.Medium);
                ticketed++;
            }
        }

        var emailable = people.Count(BroadcastRules.CanEmail);
        if (channels.Email)
        {
            var ids = people.Select(u => u.Id).ToList();
            // Minutes for a long list, and it must survive this request ending. The mailer logs and swallows
            // per-recipient failures, so the task can't fault and take the process with it.
            _ = Task.Run(() => _mailer.SendStaffMessageToAsync(ids, title, body, link));
        }

        _logger.LogInformation("Targeted broadcast \"{Title}\" to {Count} customers (bell {Bell}, tickets {Tickets}, mail {Mail})",
            title, people.Count, notified, ticketed, channels.Email ? emailable : 0);

        return Ok(new { total = people.Count, notified, ticketed, emailQueued = channels.Email ? emailable : 0 });
    }

    private List<AppUser> Audience(BroadcastAudienceInput? input)
    {
        input ??= new BroadcastAudienceInput(BroadcastSegment.All, null, null);
        return BroadcastRules.Audience(_store.GetUsers(), input.Segment,
            BroadcastRules.NormalizeTags(input.Tags), input.UserIds ?? new List<int>());
    }
}
