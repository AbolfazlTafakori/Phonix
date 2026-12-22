namespace Phonix.Api.Models;

public interface IContentItem
{
    int Id { get; set; }
    int SortOrder { get; set; }
}

public class HeroSlide : IContentItem
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Image { get; set; } = "";
    public string Logo { get; set; } = "";
    public string ButtonText { get; set; } = "";
    public string ButtonLink { get; set; } = "";
    // Premium hero extras — all optional; the slide renders fine when they're blank/null.
    public string Eyebrow { get; set; } = "";
    public string Badge { get; set; } = "";
    public long? PriceFrom { get; set; }
    public long? OldPrice { get; set; }
    public string SecondaryButtonText { get; set; } = "";
    public string SecondaryButtonLink { get; set; } = "";
    public string AccentColor { get; set; } = "";
    // Multiplier for the accent glow halo; null/0 → default 1× size.
    public double? AccentScale { get; set; }
    // Per-banner trust badges + the colour of their chip halo/icon (empty → falls back to AccentColor).
    public List<TrustItem> Trust { get; set; } = new();
    public string TrustColor { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public class HomeCategory : IContentItem
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Href { get; set; } = "";
    public string IconClass { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public class Showcase : IContentItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Image { get; set; } = "";
    public string? Logo { get; set; }
    public string Href { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public class BlogPost : IContentItem
{
    public int Id { get; set; }
    public string Slug { get; set; } = "";
    public string Tag { get; set; } = "";
    public string Title { get; set; } = "";
    public string Excerpt { get; set; } = "";
    public string Content { get; set; } = "";
    public string Date { get; set; } = "";
    public string Image { get; set; } = "";
    // When true, the post is eligible for the home-page blog showcase. If no post is flagged, the home
    // page falls back to the most recent active posts so the section is never empty.
    public bool FeaturedOnHome { get; set; }
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
}

public class NavLink
{
    public string Label { get; set; } = "";
    public string Href { get; set; } = "";
    public bool HasMenu { get; set; }
}

public class StatItem
{
    public string? Value { get; set; }
    public string Label { get; set; } = "";
    public string? Icon { get; set; }
}

public class TrustItem
{
    public string Icon { get; set; } = "";
    public string Label { get; set; } = "";
}

public class SocialLink
{
    public string Label { get; set; } = "";
    public string Icon { get; set; } = "";
    public string Href { get; set; } = "";
}

public class BrandInfo
{
    public string SiteName { get; set; } = "";
    public string LogoLine1 { get; set; } = "";
    public string LogoLine2 { get; set; } = "";
    public string Logo { get; set; } = "";
}

public class HeaderContent
{
    public string SearchPlaceholder { get; set; } = "";
    public string CartLabel { get; set; } = "";
    public string CartLink { get; set; } = "";
    public string AccountLabel { get; set; } = "";
    public string AccountLink { get; set; } = "";
    public List<NavLink> NavLinks { get; set; } = new();
}

// The thin promo strip above the header on every page. The defaults are the text the strip carried when it
// was still hard-coded, so a site that has never edited it keeps showing exactly what it showed before.
// An empty ButtonLabel hides the button; Enabled = false hides the whole strip.
public class PromoBarContent
{
    public bool Enabled { get; set; } = true;
    public string Emoji { get; set; } = "🎉";
    public string Text { get; set; } = "جشنواره تابستانی فونیکس وریفای! تخفیف‌های ویژه تا ۳۰ درصد روی آیتم‌های محبوب خدمات";
    public string ButtonLabel { get; set; } = "مشاهده تخفیف‌ها";
    public string ButtonLink { get; set; } = "/products";
}

public class SectionTitles
{
    public string CategoriesTitle { get; set; } = "";
    public string BestSellersTitle { get; set; } = "";
    public string BlogTitle { get; set; } = "";
}

public class FooterColumn
{
    public string Title { get; set; } = "";
    public List<NavLink> Links { get; set; } = new();
}

public class FooterContact
{
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public string Hours { get; set; } = "";
    public string Address { get; set; } = "";
}

// One trust badge in the footer (e.g. eNamad, Samandehi). Hidden entirely when Enabled is false, so the
// admin can take a seal offline without deleting it.
public class TrustSeal
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string Link { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public class FooterContent
{
    public string AboutTitle { get; set; } = "";
    public string AboutText { get; set; } = "";
    public string LinksTitle { get; set; } = "";        // legacy single-column links (kept for back-compat)
    public List<NavLink> Links { get; set; } = new();   // legacy — superseded by Columns
    public List<FooterColumn> Columns { get; set; } = new();
    public FooterContact Contact { get; set; } = new();
    public List<TrustSeal> TrustSeals { get; set; } = new();
    public List<SocialLink> Socials { get; set; } = new();
    public string Copyright { get; set; } = "";
}

public class SiteContent
{
    public BrandInfo Brand { get; set; } = new();
    public HeaderContent Header { get; set; } = new();
    public PromoBarContent PromoBar { get; set; } = new();
    public List<StatItem> Stats { get; set; } = new();
    public SectionTitles Sections { get; set; } = new();
    public FooterContent Footer { get; set; } = new();
    // Auto-switch interval (seconds) for the home-page blog showcase. 0 disables auto-switching, leaving
    // only manual selection.
    public int BlogAutoplaySeconds { get; set; } = 5;
    // Master switch for the home-page reviews section: off (default) hides it entirely — handy at launch
    // before any reviews exist. The carousel also stays hidden when no comment is flagged for the home page.
    public bool TestimonialsEnabled { get; set; }
    public int TestimonialsAutoplaySeconds { get; set; } = 5;
    // The notice above the device-info box on a customer's order. Kept here, not in the code, because the
    // article it points at is ours to move or rewrite — the same lesson the footer's phone number taught.
    public SeatInfoGuide SeatInfoGuide { get; set; } = new();
}

// What the buyer is told before filing their device details, and where to read how. Text is the headline,
// LinkText is the words the link is on, so the article is plainly a link and not just a sentence about one.
// A blank Url hides the whole notice.
public class SeatInfoGuide
{
    public string Text { get; set; } = "مشخصات دستگاه خود را طبق مقاله‌ی زیر ثبت کنید";
    public string LinkText { get; set; } = "مقاله‌ی راهنمای ثبت مشخصات دستگاه";
    public string Url { get; set; } = "https://phoenixverify.com/blog/device-info-guide";
}

public class AdvancedSettings
{
    public string MetaTitle { get; set; } = "";
    public string MetaDescription { get; set; } = "";
    public string MetaKeywords { get; set; } = "";
    public bool MaintenanceMode { get; set; }
    public string MaintenanceTitle { get; set; } = "";
    public string MaintenanceMessage { get; set; } = "";
    public string AnalyticsId { get; set; } = "";
    public string CustomHeadScript { get; set; } = "";
    public string Terms { get; set; } = "";
}
