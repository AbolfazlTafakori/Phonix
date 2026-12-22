using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Phonix.Api.Data;
using Phonix.Api.Models;
using Phonix.Api.Security;

namespace Phonix.Api.Controllers;

[ApiController]
[Route("api/hero")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("layout")]
public class HeroController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly Services.IFileStorageService _files;
    public HeroController(IDataStore store, Services.IFileStorageService files)
    {
        _store = store;
        _files = files;
    }

    [AllowAnonymous]
    [HttpGet]
    public IEnumerable<HeroSlide> Get() => _store.GetHeroSlides();

    [AllowAnonymous]
    [HttpGet("{id:int}")]
    public ActionResult<HeroSlide> Get(int id) => _store.GetHeroSlide(id) is { } s ? s : NotFound();

    [HttpPost]
    public ActionResult<HeroSlide> Create(HeroSlide input) => _store.AddHeroSlide(input);

    [HttpPut("{id:int}")]
    public ActionResult<HeroSlide> Update(int id, HeroSlide input)
    {
        var old = _store.GetHeroSlide(id);
        input.Id = id;
        if (!_store.UpdateHeroSlide(input)) return NotFound();
        Services.OrphanCleanup.Queue(_files, _store, old?.Image, old?.Logo);
        return _store.GetHeroSlide(id)!;
    }

    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id)
    {
        var old = _store.GetHeroSlide(id);
        if (!_store.DeleteHeroSlide(id)) return NotFound();
        Services.OrphanCleanup.Queue(_files, _store, old?.Image, old?.Logo);
        return NoContent();
    }
}

[ApiController]
[Route("api/home-categories")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("layout")]
public class HomeCategoriesController : ControllerBase
{
    private readonly IDataStore _store;
    public HomeCategoriesController(IDataStore store) => _store = store;

    [AllowAnonymous]
    [HttpGet]
    public IEnumerable<HomeCategory> Get() => _store.GetHomeCategories();

    [AllowAnonymous]
    [HttpGet("{id:int}")]
    public ActionResult<HomeCategory> Get(int id) => _store.GetHomeCategory(id) is { } c ? c : NotFound();

    [HttpPost]
    public ActionResult<HomeCategory> Create(HomeCategory input) => _store.AddHomeCategory(input);

    [HttpPut("{id:int}")]
    public ActionResult<HomeCategory> Update(int id, HomeCategory input)
    {
        input.Id = id;
        return _store.UpdateHomeCategory(input) ? _store.GetHomeCategory(id)! : NotFound();
    }

    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id) => _store.DeleteHomeCategory(id) ? NoContent() : NotFound();
}

[ApiController]
[Route("api/showcase")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("layout")]
public class ShowcaseController : ControllerBase
{
    private readonly IDataStore _store;
    private readonly Services.IFileStorageService _files;
    public ShowcaseController(IDataStore store, Services.IFileStorageService files)
    {
        _store = store;
        _files = files;
    }

    [AllowAnonymous]
    [HttpGet]
    public IEnumerable<Showcase> Get() => _store.GetShowcase();

    [AllowAnonymous]
    [HttpGet("{id:int}")]
    public ActionResult<Showcase> Get(int id) => _store.GetShowcaseItem(id) is { } s ? s : NotFound();

    [HttpPost]
    public ActionResult<Showcase> Create(Showcase input) => _store.AddShowcase(input);

    [HttpPut("{id:int}")]
    public ActionResult<Showcase> Update(int id, Showcase input)
    {
        var old = _store.GetShowcaseItem(id);
        input.Id = id;
        if (!_store.UpdateShowcase(input)) return NotFound();
        Services.OrphanCleanup.Queue(_files, _store, old?.Image, old?.Logo);
        return _store.GetShowcaseItem(id)!;
    }

    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id)
    {
        var old = _store.GetShowcaseItem(id);
        if (!_store.DeleteShowcase(id)) return NotFound();
        Services.OrphanCleanup.Queue(_files, _store, old?.Image, old?.Logo);
        return NoContent();
    }
}

[ApiController]
[Route("api/blog")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("blog")]
public class BlogController : ControllerBase
{
    private readonly IDataStore _store;
    public BlogController(IDataStore store) => _store = store;

    [AllowAnonymous]
    [HttpGet]
    public IEnumerable<BlogPost> Get() => _store.GetBlogPosts();

    [AllowAnonymous]
    [HttpGet("{id:int}")]
    public ActionResult<BlogPost> Get(int id) => _store.GetBlogPost(id) is { } p ? p : NotFound();

    [HttpPost]
    public ActionResult<BlogPost> Create(BlogPost input) => _store.AddBlogPost(input);

    [HttpPut("{id:int}")]
    public ActionResult<BlogPost> Update(int id, BlogPost input)
    {
        input.Id = id;
        return _store.UpdateBlogPost(input) ? _store.GetBlogPost(id)! : NotFound();
    }

    [HttpDelete("{id:int}")]
    public IActionResult Delete(int id) => _store.DeleteBlogPost(id) ? NoContent() : NotFound();
}

[ApiController]
[Route("api/site-content")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("layout")]
public class SiteContentController : ControllerBase
{
    private readonly IDataStore _store;
    public SiteContentController(IDataStore store) => _store = store;

    [AllowAnonymous]
    [HttpGet]
    public SiteContent Get() => _store.GetSiteContent();

    [HttpPut]
    public SiteContent Update(SiteContent input)
    {
        input.PromoBar = NormalizePromoBar(input.PromoBar);
        input.SeatInfoGuide = NormalizeSeatInfoGuide(input.SeatInfoGuide);
        _store.UpdateSiteContent(input);
        return _store.GetSiteContent();
    }

    // The device-info notice is shown to buyers, so its link gets the same treatment as the promo strip's:
    // a page of this site or a plain web address, nothing else. An address that doesn't pass leaves the whole
    // notice hidden rather than putting a link nobody can vouch for in front of a customer.
    public static SeatInfoGuide NormalizeSeatInfoGuide(SeatInfoGuide? guide)
    {
        guide ??= new SeatInfoGuide();
        static string Clamp(string? s, int max) { var t = (s ?? "").Trim(); return t.Length > max ? t[..max] : t; }
        guide.Text = Clamp(guide.Text, 300);
        guide.LinkText = Clamp(guide.LinkText, 120);
        var link = Clamp(guide.Url, 500);
        var safe = (link.StartsWith('/') && !link.StartsWith("//"))
                   || link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                   || link.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        guide.Url = safe ? link : "";
        return guide;
    }

    // The strip renders on every page, so it is bounded and its link is kept to a page of this site or a plain
    // web address — anything else (javascript:, data:, a protocol-relative //host) is dropped, which hides the
    // button rather than shipping a link nobody can vouch for. A save that omits the strip altogether (an admin
    // page loaded before it existed) gets the defaults instead of a null the storefront can't render.
    public static PromoBarContent NormalizePromoBar(PromoBarContent? bar)
    {
        bar ??= new PromoBarContent();
        static string Clamp(string? s, int max) { var t = (s ?? "").Trim(); return t.Length > max ? t[..max] : t; }
        bar.Emoji = Clamp(bar.Emoji, 8);
        bar.Text = Clamp(bar.Text, 300);
        bar.ButtonLabel = Clamp(bar.ButtonLabel, 40);
        var link = Clamp(bar.ButtonLink, 500);
        var safe = (link.StartsWith('/') && !link.StartsWith("//"))
                   || link.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                   || link.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        bar.ButtonLink = safe ? link : "";
        return bar;
    }
}

[ApiController]
[Route("api/advanced-settings")]
[Authorize(Roles = AuthExtensions.StaffRoles)]
[AdminPermission("pages")]
public class AdvancedSettingsController : ControllerBase
{
    private readonly IDataStore _store;
    public AdvancedSettingsController(IDataStore store) => _store = store;

    [AllowAnonymous]
    [HttpGet]
    public AdvancedSettings Get() => _store.GetAdvancedSettings();

    [HttpPut]
    public AdvancedSettings Update(AdvancedSettings input)
    {
        // CustomHeadScript is raw JavaScript that runs for every visitor, so whoever can set it can act as
        // any admin who later opens the site (the session cookie rides along and the double-submit CSRF
        // cookie is readable from script by design). The rest of this page is ordinary content a Support
        // member with the "pages" permission should be able to edit, so only this one field is held back to
        // Admin — a Support edit keeps whatever is already stored instead of being rejected outright.
        if (!User.IsInRole(nameof(UserRole.Admin)))
            input.CustomHeadScript = _store.GetAdvancedSettings().CustomHeadScript;

        _store.UpdateAdvancedSettings(input);
        return _store.GetAdvancedSettings();
    }
}
