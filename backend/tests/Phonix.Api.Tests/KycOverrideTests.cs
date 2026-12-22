using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Services;
using Xunit;

namespace Phonix.Api.Tests;

// Undoing a level-2 identity that was already approved. DecideKyc only ever applies to a Pending request —
// so the panel and the receipt bot can never both settle one — which left an approval made in error with
// nothing to reverse it. Seed ref: user 6 = negar (level 0, no cards).
public class KycOverrideTests
{
    private static KycRequest Approved(IDataStore store, int userId)
    {
        var kyc = store.SubmitKyc(new KycRequest { UserId = userId, FullName = "نگار", NationalId = "0012345678" });
        var decided = store.DecideKyc(kyc.Id, KycStatus.Approved, null, DecisionVia.Site, "owner");
        Assert.True(decided.Applied);
        Assert.Equal(2, store.GetUser(userId)!.VerificationLevel);
        return decided.Item!;
    }

    [Fact]
    public void Revoking_an_approved_identity_rejects_it_and_takes_the_user_off_level_two()
    {
        var store = TestStore.Create();
        var kyc = Approved(store, 6);

        var revoked = store.OverrideKyc(kyc.Id, KycStatus.Rejected, "مدرک با کد ملی هم‌خوانی نداشت", DecisionVia.Site, "owner");

        Assert.True(revoked.Applied);
        Assert.Equal(KycStatus.Rejected, revoked.Item!.Status);
        Assert.Equal("مدرک با کد ملی هم‌خوانی نداشت", store.GetKycForUser(6)!.RejectionReason);
        var user = store.GetUser(6)!;
        Assert.Equal(0, user.VerificationLevel);   // no approved card, so there is no level 1 to fall back to
        Assert.False(user.Verified);
    }

    [Fact]
    public void Revoking_falls_back_to_level_one_when_the_user_still_holds_an_approved_card()
    {
        var store = TestStore.Create();
        var card = store.AddCard(6, "6037991234567893", "نگار شریفی", "/uploads/c.png").Card!;
        store.SetCardStatus(card.Id, BankCardStatus.Approved, null);
        var kyc = Approved(store, 6);

        store.OverrideKyc(kyc.Id, KycStatus.Rejected, null, DecisionVia.Site, "owner");

        Assert.Equal(1, store.GetUser(6)!.VerificationLevel);
    }

    [Fact]
    public void Only_a_decided_request_can_be_corrected()
    {
        var store = TestStore.Create();
        var kyc = Approved(store, 6);
        Assert.True(store.OverrideKyc(kyc.Id, KycStatus.Rejected, null, DecisionVia.Site, "owner").Applied);

        // Second attempt: already rejected, so nothing is applied and the user is not dropped twice.
        var again = store.OverrideKyc(kyc.Id, KycStatus.Rejected, null, DecisionVia.Site, "owner");
        Assert.False(again.Applied);
        Assert.NotNull(again.Item);
        Assert.False(store.OverrideKyc(99999, KycStatus.Rejected, null, DecisionVia.Site, "owner").Applied);
    }

    [Fact]
    public void A_rejection_made_in_error_can_be_approved_again()
    {
        var store = TestStore.Create();
        var kyc = Approved(store, 6);
        store.OverrideKyc(kyc.Id, KycStatus.Rejected, "اشتباهی رد شد", DecisionVia.Site, "owner");

        var again = store.OverrideKyc(kyc.Id, KycStatus.Approved, null, DecisionVia.Site, "owner");

        Assert.True(again.Applied);
        Assert.Equal(KycStatus.Approved, store.GetKycForUser(6)!.Status);
        Assert.Null(store.GetKycForUser(6)!.RejectionReason);   // the old reason must not stay on an approved one
        var user = store.GetUser(6)!;
        Assert.Equal(2, user.VerificationLevel);
        Assert.True(user.Verified);
    }

    [Fact]
    public void A_pending_request_is_never_corrected_here()
    {
        var store = TestStore.Create();
        var kyc = store.SubmitKyc(new KycRequest { UserId = 6, FullName = "نگار", NationalId = "0012345678" });

        // Still awaiting its first decision: that belongs to DecideKyc, which the bot shares — overriding it
        // here would reopen exactly the double-decision race that guard exists for.
        Assert.False(store.OverrideKyc(kyc.Id, KycStatus.Approved, null, DecisionVia.Site, "owner").Applied);
        Assert.Equal(KycStatus.Pending, store.GetKycForUser(6)!.Status);
    }

    [Fact]
    public void Deleting_an_approved_request_removes_it_and_takes_the_level_with_it()
    {
        var store = TestStore.Create();
        var kyc = Approved(store, 6);

        Assert.True(store.DeleteKyc(kyc.Id));

        Assert.Null(store.GetKycForUser(6));
        Assert.Equal(0, store.GetUser(6)!.VerificationLevel);
        Assert.False(store.DeleteKyc(kyc.Id));   // already gone
    }
}
