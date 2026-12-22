using Phonix.Api.Data;
using Phonix.Api.Models;
using Xunit;

namespace Phonix.Api.Tests;

// One click here can write to the whole customer base, so the rule that decides WHO gets it is tested group
// by group — including the groups that must stay empty.
public class BroadcastAudienceTests
{
    private static AppUser Person(int id, string name, UserRole role = UserRole.Customer, int orders = 0,
        long wallet = 0, int level = 0, bool blocked = false, long? telegram = null, params string[] tags) =>
        new()
        {
            Id = id, Name = name, Username = name, Role = role, Orders = orders, Wallet = wallet,
            VerificationLevel = level, Blocked = blocked, TelegramChatId = telegram, Tags = tags.ToList(),
        };

    private static readonly List<AppUser> Shop = new()
    {
        Person(1, "buyer", orders: 3, wallet: 50_000, level: 2, telegram: 991, tags: "عمده"),
        Person(2, "browser"),
        Person(3, "blocked-buyer", orders: 1, blocked: true),
        Person(4, "staff", role: UserRole.Support, orders: 5),
        Person(5, "wholesaler", orders: 1, tags: "VIP", wallet: 0),
    };

    private static List<string> Names(IEnumerable<AppUser> users) => users.Select(u => u.Username).OrderBy(n => n).ToList();

    [Fact]
    public void Everyone_means_every_customer_who_can_still_shop()
    {
        Assert.Equal(new[] { "browser", "buyer", "wholesaler" }, Names(BroadcastRules.Audience(Shop, BroadcastSegment.All)));
    }

    [Fact]
    public void Buyers_and_non_buyers_split_the_shop_between_them()
    {
        Assert.Equal(new[] { "buyer", "wholesaler" }, Names(BroadcastRules.Audience(Shop, BroadcastSegment.Buyers)));
        Assert.Equal(new[] { "browser" }, Names(BroadcastRules.Audience(Shop, BroadcastSegment.NonBuyers)));
    }

    [Fact]
    public void The_narrow_groups_pick_out_what_they_say_they_do()
    {
        Assert.Equal(new[] { "buyer" }, Names(BroadcastRules.Audience(Shop, BroadcastSegment.WalletHolders)));
        Assert.Equal(new[] { "buyer" }, Names(BroadcastRules.Audience(Shop, BroadcastSegment.Verified)));
        Assert.Equal(new[] { "buyer" }, Names(BroadcastRules.Audience(Shop, BroadcastSegment.TelegramLinked)));
    }

    [Fact]
    public void A_label_reaches_the_people_carrying_it_however_it_was_typed()
    {
        var tagged = BroadcastRules.Audience(Shop, BroadcastSegment.Tagged, new[] { "  vip  " }.ToList());
        Assert.Equal(new[] { "wholesaler" }, Names(tagged));
    }

    // The dangerous reading of "no label chosen" is "everybody". It has to be nobody.
    [Fact]
    public void Choosing_no_label_reaches_nobody()
    {
        Assert.Empty(BroadcastRules.Audience(Shop, BroadcastSegment.Tagged, new List<string>()));
        Assert.Empty(BroadcastRules.Audience(Shop, BroadcastSegment.Tagged, BroadcastRules.NormalizeTags(new[] { "   ", "" })));
    }

    // Naming an account one by one means that account: a blocked customer staff deliberately ticked, or a
    // colleague, still gets the message.
    [Fact]
    public void Picking_people_by_hand_overrides_the_group_rules()
    {
        var picked = BroadcastRules.Audience(Shop, BroadcastSegment.Picked, null, new[] { 3, 4, 3 });
        Assert.Equal(new[] { "blocked-buyer", "staff" }, Names(picked));
    }

    [Fact]
    public void Labels_are_tidied_before_they_are_stored_or_matched()
    {
        var tags = BroadcastRules.NormalizeTags(new[] { " VIP ", "vip", "", "   ", new string('x', 41), "عمده" });
        Assert.Equal(new[] { "VIP", "عمده" }, tags);
    }

    [Fact]
    public void Only_a_confirmed_address_is_mailable()
    {
        Assert.False(BroadcastRules.CanEmail(new AppUser { Email = "a@b.com", EmailVerified = false }));
        Assert.False(BroadcastRules.CanEmail(new AppUser { Email = "", EmailVerified = true }));
        Assert.True(BroadcastRules.CanEmail(new AppUser { Email = "a@b.com", EmailVerified = true }));
    }
}

// What the audience rule does with records written before labels existed, or by a peer that sends a null
// list: a crash here would be a crash in the count every send is decided on.
public class BroadcastLegacyUserTests
{
    [Fact]
    public void A_customer_from_before_labels_existed_is_simply_untagged()
    {
        var legacy = new AppUser { Id = 1, Username = "legacy", Role = UserRole.Customer, Orders = 1 };
        legacy.Tags = null!; // what a record restored from an older build deserializes to

        Assert.False(BroadcastRules.HasTag(legacy, new[] { "VIP" }));
        Assert.Empty(BroadcastRules.Audience(new[] { legacy }, BroadcastSegment.Tagged, new[] { "VIP" }));
        // and they are still reachable by every group that doesn't ask about labels
        Assert.Single(BroadcastRules.Audience(new[] { legacy }, BroadcastSegment.All));
        Assert.Single(BroadcastRules.Audience(new[] { legacy }, BroadcastSegment.Buyers));
    }
}
