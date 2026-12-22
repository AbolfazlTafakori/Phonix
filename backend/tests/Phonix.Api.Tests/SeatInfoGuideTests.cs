using Phonix.Api.Controllers;
using Phonix.Api.Models;
using Xunit;

namespace Phonix.Api.Tests;

// The notice above the device-info box is panel-managed text with a link in it, which makes its address the
// interesting part: it is shown to buyers, so it gets the same treatment as the promo strip's link.
public class SeatInfoGuideTests
{
    [Fact]
    public void A_shop_that_never_touched_it_still_points_buyers_at_the_article()
    {
        var guide = new SiteContent().SeatInfoGuide;

        Assert.Equal("https://phoenixverify.com/blog/device-info-guide", guide.Url);
        Assert.False(string.IsNullOrWhiteSpace(guide.Text));
        Assert.False(string.IsNullOrWhiteSpace(guide.LinkText));
    }

    [Theory]
    [InlineData("https://phoenixverify.com/blog/device-info-guide", true)]
    [InlineData("http://phoenixverify.com/blog/x", true)]
    [InlineData("/blog/device-info-guide", true)]           // a page of this site
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,<script>", false)]
    [InlineData("//evil.example.com/x", false)]             // protocol-relative: not ours to vouch for
    public void Only_an_address_worth_showing_a_customer_survives(string url, bool kept)
    {
        var guide = SiteContentController.NormalizeSeatInfoGuide(new SeatInfoGuide { Url = url });

        Assert.Equal(kept ? url : "", guide.Url);
    }

    [Fact]
    public void The_wording_is_trimmed_and_bounded()
    {
        var guide = SiteContentController.NormalizeSeatInfoGuide(new SeatInfoGuide
        {
            Text = "  " + new string('ا', 400) + "  ",
            LinkText = "  مقاله  ",
            Url = "  https://phoenixverify.com/blog/device-info-guide  ",
        });

        Assert.Equal(300, guide.Text.Length);
        Assert.Equal("مقاله", guide.LinkText);
        Assert.Equal("https://phoenixverify.com/blog/device-info-guide", guide.Url);
    }

    // A panel page saved before this field existed sends no guide at all; the shop must not end up with a
    // null the storefront can't read.
    [Fact]
    public void A_save_that_omits_it_gets_the_defaults()
    {
        var guide = SiteContentController.NormalizeSeatInfoGuide(null);

        Assert.Equal("https://phoenixverify.com/blog/device-info-guide", guide.Url);
    }
}
