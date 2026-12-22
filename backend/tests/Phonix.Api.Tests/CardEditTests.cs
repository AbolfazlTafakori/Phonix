using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Security;
using Phonix.Api.Services;
using Xunit;

namespace Phonix.Api.Tests;

// Correcting a bank card that was turned down, instead of registering a second one and leaving staff to
// work out which is current. Seed ref: user 6 = negar (level 0, no cards).
public class CardEditTests
{
    private const string Number = "6037991234567893";
    private const string Other = "5892101234567895";

    private static BankCard Rejected(IDataStore store, int userId = 6)
    {
        var card = store.AddCard(userId, Number, "نگار شریفی", "/uploads/c.png").Card!;
        store.DecideCard(card.Id, BankCardStatus.Rejected, "عکس خوانا نیست", DecisionVia.Site, "owner");
        return store.GetCard(card.Id)!;
    }

    [Fact]
    public void A_rejected_card_can_be_corrected_and_goes_back_for_review()
    {
        var store = TestStore.Create();
        var card = Rejected(store);

        var updated = store.UpdateCard(6, card.Id, Number, "نگار شریفی", "/uploads/better.png").Card!;

        Assert.Equal(BankCardStatus.Pending, updated.Status);
        Assert.Equal("/uploads/better.png", updated.CardImage);
        Assert.Null(updated.Note);
        Assert.Null(updated.RejectionReason);
        Assert.Null(updated.DecidedVia);           // the old decision trail must not survive the correction,
        Assert.Null(updated.DecidedBy);            // or the panel and the bot would read it as already settled
        Assert.Null(updated.DecidedAtUtc);
        Assert.Single(store.GetUserCards(6));      // corrected in place, not a second card
        // Back in the queue means staff can decide it again, which DecideCard allows only while Pending.
        Assert.True(store.DecideCard(card.Id, BankCardStatus.Approved, null, DecisionVia.Site, "owner").Applied);
    }

    [Fact]
    public void Only_a_rejected_card_can_be_edited()
    {
        var store = TestStore.Create();
        var pending = store.AddCard(6, Number, "نگار شریفی", "/uploads/c.png").Card!;

        // Pending: already in front of staff, and possibly in the bot's chat.
        Assert.Equal("فقط کارتی که رد شده قابل ویرایش است.", store.UpdateCard(6, pending.Id, Number, "نگار شریفی", "/uploads/x.png").Error);

        store.DecideCard(pending.Id, BankCardStatus.Approved, null, DecisionVia.Site, "owner");
        // Approved: this is the evidence behind the owner's level 1.
        Assert.Equal("فقط کارتی که رد شده قابل ویرایش است.", store.UpdateCard(6, pending.Id, Number, "نگار شریفی", "/uploads/x.png").Error);
    }

    [Fact]
    public void A_card_can_only_be_edited_by_its_owner()
    {
        var store = TestStore.Create();
        var card = Rejected(store);

        var result = store.UpdateCard(1, card.Id, Number, "علی محمدی", "/uploads/x.png");

        Assert.Equal("این کارت متعلق به شما نیست.", result.Error);
        Assert.Equal(BankCardStatus.Rejected, store.GetCard(card.Id)!.Status);
    }

    [Fact]
    public void Correcting_keeps_the_card_number_rules_but_does_not_collide_with_itself()
    {
        var store = TestStore.Create();
        var card = Rejected(store);

        // The same number it already holds is not "already registered" — the duplicate check skips this card.
        Assert.Null(store.UpdateCard(6, card.Id, Number, "نگار شریفی", "/uploads/c.png").Error);
        store.DecideCard(card.Id, BankCardStatus.Rejected, null, DecisionVia.Site, "owner");

        Assert.Equal("شماره کارت باید ۱۶ رقم باشد.", store.UpdateCard(6, card.Id, "1234", "نگار شریفی", "/uploads/c.png").Error);
        Assert.Equal("شماره کارت نامعتبر است.", store.UpdateCard(6, card.Id, "6037991234567890", "نگار شریفی", "/uploads/c.png").Error);

        // A second card of the user's own still blocks the number.
        var second = store.AddCard(6, Other, "نگار شریفی", "/uploads/c2.png").Card!;
        Assert.Equal("این کارت قبلاً ثبت شده است.", store.UpdateCard(6, card.Id, Other, "نگار شریفی", "/uploads/c.png").Error);
        Assert.Equal(BankCardStatus.Pending, store.GetCard(second.Id)!.Status);
    }

    [Fact]
    public void The_name_on_a_card_is_persian_only()
    {
        var store = TestStore.Create();
        const string refusal = "نام صاحب کارت باید فقط با حروف فارسی نوشته شود.";

        Assert.Equal(refusal, store.AddCard(6, Number, "Negar Sharifi", "/uploads/c.png").Error);
        Assert.Equal(refusal, store.AddCard(6, Number, "نگار Sharifi", "/uploads/c.png").Error);
        Assert.Equal(refusal, store.AddCard(6, Number, "نگار ۱۲۳", "/uploads/c.png").Error);
        Assert.Null(store.AddCard(6, Number, "نگار شریفی", "/uploads/c.png").Error);

        var card = store.GetUserCards(6)[0];
        store.DecideCard(card.Id, BankCardStatus.Rejected, null, DecisionVia.Site, "owner");
        Assert.Equal(refusal, store.UpdateCard(6, card.Id, Number, "Negar", "/uploads/c.png").Error);
    }

    [Theory]
    [InlineData("نگار شریفی", true)]
    [InlineData("محمدحسین آقایی‌زاده", true)]   // نیم‌فاصله
    [InlineData("علی", true)]
    [InlineData("Ali", false)]
    [InlineData("علی1", false)]
    [InlineData("علی ۲", false)]
    [InlineData("ali@example.com", false)]
    [InlineData("", false)]
    [InlineData("ع", false)]
    public void Persian_name_validation(string value, bool expected)
        => Assert.Equal(expected, InputValidation.IsPersianName(value));
}
