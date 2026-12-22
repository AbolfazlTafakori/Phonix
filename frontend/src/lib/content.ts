import { cache } from "react";
import { api } from "./api";
import { defaultPromoBar } from "./promoBar";
import type { HeroSlide, HomeCategory, Showcase, BlogPost, SiteContent, AdvancedSettings, Comment, Category } from "./types";
import {
  categories as homeCats,
  products as homeProducts,
  navLinks as homeNav,
  footerLinks as homeFooter,
} from "@/data/home";

function sortActive<T extends { sortOrder: number; isActive: boolean }>(items: T[]): T[] {
  return items.filter((i) => i.isActive).sort((a, b) => a.sortOrder - b.sortOrder);
}

export const defaultHeroSlides: HeroSlide[] = [
  {
    id: 1,
    title: "اکانت نتفلیکس ۴K Ultra HD",
    description:
      "تحویل آنی روی پروفایل اختصاصی شما، با کیفیت Ultra HD و گارانتی کامل دورهٔ اشتراک. دسترسی به هزاران فیلم و سریال محبوب نتفلیکس بدون محدودیت.",
    image: "/figma/hero-tv.webp",
    logo: "/figma/hero-netflix-n.webp",
    eyebrow: "اکانت اوریجینال · گارانتی کامل",
    badge: "۲۰٪ تخفیف",
    priceFrom: 99000,
    oldPrice: 125000,
    buttonText: "خرید اشتراک",
    buttonLink: "#",
    secondaryButtonText: "مشاهده پلن‌ها",
    secondaryButtonLink: "#",
    accentColor: "#e60053",
    accentScale: 1,
    trust: [
      { icon: "bolt", label: "تحویل آنی" },
      { icon: "shield", label: "گارانتی کامل" },
      { icon: "lock", label: "پرداخت امن" },
      { icon: "headset", label: "پشتیبانی ۲۴/۷" },
    ],
    trustColor: "",
    sortOrder: 1,
    isActive: true,
  },
];

export const defaultSiteContent: SiteContent = {
  brand: { siteName: "Phoenix Verify", logoLine1: "Phoenix", logoLine2: "Verify", logo: "/figma/logo-phoenix.webp" },
  header: {
    searchPlaceholder: "جست و جو ...",
    cartLabel: "سبد خرید",
    cartLink: "#",
    accountLabel: "حساب کاربری",
    accountLink: "/login",
    navLinks: homeNav.map((l) => ({ label: l.label, href: l.href, hasMenu: l.hasMenu })),
  },
  // Same defaults as the API's PromoBarContent, so the strip reads the same while the API is unreachable.
  promoBar: defaultPromoBar,
  stats: [
    { value: null, label: "پرداخت امن", icon: "/figma/icon-secure.webp" },
    { value: null, label: "پشتیبانی آنلاین", icon: "/figma/icon-support.webp" },
    { value: "+10,000", label: "خرید ثبت شده", icon: null },
  ],
  sections: { categoriesTitle: "لیست محصولات", bestSellersTitle: "محصولات پر فروش", blogTitle: "مطالب وبلاگ" },
  footer: {
    aboutTitle: "فونیکس وریفای",
    aboutText: "مرجع حساب‌های وریفای‌شده‌ی پلتفرم‌های محبوب، با ضمانت اصالت و پشتیبانی واقعی.",
    linksTitle: "لینک های مهم",
    links: homeFooter.map((l) => ({ label: l.label, href: l.href })),
    columns: [
      {
        title: "دسترسی سریع",
        links: [
          { label: "فروشگاه", href: "/films" },
          { label: "محصولات پرفروش", href: "/products" },
          { label: "وبلاگ", href: "/blog" },
          { label: "قوانین و مقررات", href: "#" },
        ],
      },
      {
        title: "خدمات مشتریان",
        links: [
          { label: "حساب کاربری من", href: "/account" },
          { label: "پیگیری سفارش", href: "/account/orders" },
          { label: "سؤالات متداول", href: "#" },
          { label: "تماس با ما", href: "#" },
        ],
      },
    ],
    contact: { phone: "۰۲۱-۱۲۳۴۵۶۷۸", email: "support@phonix.ir", hours: "هر روز ۹ تا ۲۴", address: "" },
    trustSeals: [
      { title: "نماد اعتماد", subtitle: "eNamad", link: "#", enabled: true },
      { title: "ساماندهی", subtitle: "ارشاد", link: "#", enabled: true },
    ],
    socials: [
      { label: "twitter", icon: "twitter", href: "#" },
      { label: "Telegram", icon: "telegram", href: "#" },
      { label: "instagram", icon: "instagram", href: "#" },
    ],
    copyright: "تمام حقوق برای فونیکس وریفای محفوظ است",
  },
  // Mirrors the server's own default (SeatInfoGuide) so a page rendered before the panel is reachable
  // still shows the buyer where to read how.
  seatInfoGuide: {
    text: "مشخصات دستگاه خود را طبق مقاله‌ی زیر ثبت کنید",
    linkText: "مقاله‌ی راهنمای ثبت مشخصات دستگاه",
    url: "https://phoenixverify.com/blog/device-info-guide",
  },
  blogAutoplaySeconds: 5,
  testimonialsEnabled: false,
  testimonialsAutoplaySeconds: 5,
};

const defaultHomeCategories: HomeCategory[] = homeCats.map((c, i) => ({
  id: i + 1,
  title: c.title,
  icon: c.icon,
  href: c.href,
  iconClass: c.iconClass ?? "",
  sortOrder: i + 1,
  isActive: true,
}));

const defaultShowcase: Showcase[] = homeProducts.map((p, i) => ({
  id: i + 1,
  name: p.name,
  image: p.image,
  logo: p.logo,
  href: p.href,
  sortOrder: i + 1,
  isActive: true,
}));

// Both of the object-shaped getters below are read by the ROOT layout, so anything they return is
// dereferenced on every page. The catch only covers a failed fetch or unparseable body — a well-formed
// response of the wrong shape (an empty array, null, a partial object from a half-upgraded backend) used
// to sail through and then throw on the first property access, 500-ing the entire site. Merging over the
// defaults keeps a bad payload from ever reaching a consumer.
function withDefaults<T extends object>(value: unknown, fallback: T): T {
  if (!value || typeof value !== "object" || Array.isArray(value)) return fallback;
  return { ...fallback, ...(value as Partial<T>) };
}

export const getSiteContent = cache(async (): Promise<SiteContent> => {
  try {
    return withDefaults(await api.siteContent.getCached(), defaultSiteContent);
  } catch {
    return defaultSiteContent;
  }
});

export const getHeroSlides = cache(async (): Promise<HeroSlide[]> => {
  try {
    return sortActive(await api.hero.list());
  } catch {
    return defaultHeroSlides;
  }
});

export const getHomeCategories = cache(async (): Promise<HomeCategory[]> => {
  try {
    return sortActive(await api.homeCategories.listCached());
  } catch {
    return defaultHomeCategories;
  }
});

// The shop's real categories, for the places that link into them (the header menu). A category with no
// active products is dropped: /category/[slug] refuses to serve an empty category, so linking to one
// would be a 404 in the site-wide header. productCount counts exactly what that route filters on.
// Empty on failure — a catalogue that can't be read should cost the header its menu, not the page.
export const getShopCategories = cache(async (): Promise<Category[]> => {
  try {
    return sortActive(await api.categories.listCached()).filter((c) => c.productCount > 0);
  } catch {
    return [];
  }
});

export const getShowcase = cache(async (): Promise<Showcase[]> => {
  try {
    return sortActive(await api.showcase.list());
  } catch {
    return defaultShowcase;
  }
});

export const getBlogPosts = cache(async (): Promise<BlogPost[]> => {
  try {
    return sortActive(await api.blog.listCached());
  } catch {
    // A failed fetch used to fall back to placeholder posts carrying Lorem ipsum titles, which meant a
    // backend hiccup published filler text on the blog — and left it there for a crawler to pick up.
    // An empty list hides the section instead, the same way the testimonials fetch below behaves.
    return [];
  }
});

// Approved reviews the admin flagged for the home page. Empty (or a failed fetch) hides the section.
export const getTestimonials = cache(async (): Promise<Comment[]> => {
  try {
    return await api.testimonials.list();
  } catch {
    return [];
  }
});

export const defaultAdvanced: AdvancedSettings = {
  metaTitle: "فونیکس وریفای | Phoenix Verify",
  metaDescription: "بزرگ‌ترین مرجع ارائه حساب‌های وریفای‌شده پلتفرم‌های محبوب.",
  metaKeywords: "",
  maintenanceMode: false,
  maintenanceTitle: "سایت در حال به‌روزرسانی است",
  maintenanceMessage: "در حال ارتقای سرویس برای تجربه‌ای بهتر هستیم. لطفاً کمی بعد دوباره سر بزنید.",
  analyticsId: "",
  customHeadScript: "",
  terms: "",
};

// Read by the root layout, so this runs on every request for every page. The values it feeds there
// (analytics id, custom script, terms) are cosmetic — the maintenance gate has its own 15s cache in
// proxy.ts — so serving them from the data cache saves an API round-trip on the critical path.
export const getAdvancedSettings = cache(async (): Promise<AdvancedSettings> => {
  try {
    return withDefaults(await api.advancedSettings.getCached(), defaultAdvanced);
  } catch {
    return defaultAdvanced;
  }
});
