using Phonix.Api.Models;

namespace Phonix.Api.Data;

// Who a panel-written message goes to. Kept out of the controller because this is the part that decides how
// many inboxes a single click reaches: it is worth being able to test every group on its own, and worth
// being able to read the whole rule at once.
public enum BroadcastSegment
{
    All,            // every customer
    Buyers,         // has at least one order
    NonBuyers,      // registered, never bought
    WalletHolders,  // money sitting in the wallet
    Verified,       // identity tier 2 — the people allowed to buy the restricted products
    TelegramLinked, // reachable in the bot
    Tagged,         // carries one of the chosen labels
    Picked,         // the exact people staff ticked
}

public static class BroadcastRules
{
    // A label is free text staff typed, so it is compared the way a human would read it: trimmed, and
    // case-insensitively. Empty entries are dropped rather than matching everyone by accident.
    public static List<string> NormalizeTags(IEnumerable<string>? tags)
    {
        var seen = new List<string>();
        foreach (var raw in tags ?? Enumerable.Empty<string>())
        {
            var tag = (raw ?? "").Trim();
            if (tag.Length == 0 || tag.Length > 40) continue;
            if (!seen.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))) seen.Add(tag);
            if (seen.Count == 20) break;
        }
        return seen;
    }

    // Tags is null-checked rather than trusted: a record restored from a backup or arriving from a cluster
    // peer written by an older build has no list at all, and a crash here would be a crash in the audience
    // count that every send is decided on.
    public static bool HasTag(AppUser user, IReadOnlyList<string> tags) =>
        user.Tags is { Count: > 0 } own && own.Any(o => tags.Any(want => string.Equals(o, want, StringComparison.OrdinalIgnoreCase)));

    // Blocked accounts are left out of every group: they can't use the shop, so a promotion to them is noise
    // at best. "Picked" is the exception — staff naming an account one by one means that account, whatever
    // state it is in — and so is the panel's own ability to message a colleague, which is why staff accounts
    // are only ever reached by being picked.
    public static List<AppUser> Audience(IEnumerable<AppUser> users, BroadcastSegment segment,
        IReadOnlyList<string>? tags = null, IReadOnlyList<int>? userIds = null)
    {
        if (segment == BroadcastSegment.Picked)
        {
            var wanted = (userIds ?? Array.Empty<int>()).Distinct().ToHashSet();
            return users.Where(u => wanted.Contains(u.Id)).ToList();
        }

        // Normalized here rather than trusting the caller: a stray space in a label would otherwise quietly
        // turn a targeted message into one that reaches nobody.
        var picked = NormalizeTags(tags);
        return users.Where(u => u.Role == UserRole.Customer && !u.Blocked).Where(u => segment switch
        {
            BroadcastSegment.All => true,
            BroadcastSegment.Buyers => u.Orders > 0,
            BroadcastSegment.NonBuyers => u.Orders == 0,
            BroadcastSegment.WalletHolders => u.Wallet > 0,
            BroadcastSegment.Verified => u.VerificationLevel >= 2,
            BroadcastSegment.TelegramLinked => u.TelegramChatId is not null,
            // No label chosen is not "everybody": it is an unfinished choice, and reaches nobody.
            BroadcastSegment.Tagged => picked.Count > 0 && HasTag(u, picked),
            _ => false,
        }).ToList();
    }

    // Mail needs a confirmed address; without one the message would bounce or, worse, land on somebody who
    // never owned the account.
    public static bool CanEmail(AppUser user) => user.EmailVerified && !string.IsNullOrWhiteSpace(user.Email);
}
