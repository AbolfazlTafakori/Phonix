export type UserRole = "Customer" | "Support" | "Admin";

export type Category = {
  id: number;
  name: string;
  slug: string;
  icon: string;
  description: string;
  isActive: boolean;
  sortOrder: number;
  productCount: number;
};

export type CategoryInput = {
  name: string;
  slug: string;
  icon: string;
  description: string;
  isActive: boolean;
  sortOrder: number;
};

export type ProductFeature = { text: string; included: boolean };

export type ProductFaq = { question: string; answer: string };

export type PlanFieldType = "text" | "email" | "password" | "phone" | "textarea";

export type PlanInputField = {
  label: string;
  type: PlanFieldType;
  required: boolean;
  sensitive: boolean;
};

export type PlanTutorialMedia = {
  kind: "image" | "video";
  id: string;
};

// Per-plan "collect info from the customer" settings, shared by ProductPlan and ProductPlanInput.
export type PlanInfoSettings = {
  collectsInfo: boolean;
  // Whether each delivered seat sold under this plan asks its holder for a picture and a note after delivery,
  // what to ask for, and how many corrections the buyer may make after staff first approve it (0 = frozen).
  collectSeatInfo: boolean;
  seatInfoHint: string;
  seatInfoEditLimit: number;
  inputFields: PlanInputField[];
  warningText: string;
  tutorialText: string;
  tutorialMedia: PlanTutorialMedia[];
  allowNotes: boolean;
};

export type ProductPlan = PlanInfoSettings & {
  id: number;
  type: string;
  // Shown instead of the "X ماهه" derived from months. Empty for ordinary products.
  label: string;
  months: number;
  price: number;
  priceUsd: number;
  discountPercent: number;
  isActive: boolean;
  userCount: number;
  rules: string;
  finalPrice: number;
};

export type ProductPlanInput = PlanInfoSettings & {
  type: string;
  // Only V2Ray-projected plans carry a label; ordinary products keep the "X ماهه" wording.
  label?: string;
  months: number;
  price: number;
  priceUsd: number;
  discountPercent: number;
  isActive: boolean;
  userCount: number;
  rules: string;
};

export type Product = {
  id: number;
  name: string;
  categoryId: number;
  categoryName: string;
  price: number;
  discountPercent: number;
  finalPrice: number;
  stock: number;
  isActive: boolean;
  featured: boolean;
  image: string;
  logo: string;
  listImage: string;
  gallery: string[];
  sku: string;
  description: string;
  warning: string;
  requiredLevel: number;
  // Sold in the customer Telegram bot without a site account.
  telegramGuestSale?: boolean;
  deliveryTemplate: string;
  priceUsd: number;
  features: ProductFeature[];
  faq: ProductFaq[];
  plans: ProductPlan[];
  // When > 0 this product sells the V2Ray plans of that category instead of its own `plans` list.
  v2RayCategoryId: number;
  // Same for the WireGuard (W-UI) catalogue. A product links to one of the two.
  wireGuardCategoryId: number;
};

export type StockItemStatus = "Available" | "Reserved" | "Delivered" | "Disabled";

// One pool item, without its payload — contents are credentials and are revealed one at a time.
export type StockItem = {
  id: number;
  productId: number;
  status: StockItemStatus;
  orderId: number | null;
  unitId: number | null;
  addedBy: string | null;
  addedAtUtc: string;
  deliveredAtUtc: string | null;
};

export type StockSummary = {
  productId: number;
  name: string;
  image: string;
  autoDeliver: boolean;
  available: number;
  reserved: number;
  delivered: number;
  disabled: number;
  slotFulfillment: boolean;
  accounts: number;
  slotAvailable: number;
  slotReserved: number;
  slotDelivered: number;
  slotDisabled: number;
  // The bare service name printed on the slot-delivery message, and the plan types an account can bind to.
  serviceName: string;
  planTypes: string[];
};

// One generated seat on a multi-user stock account (labels like A0, B4 are minted by the backend).
export type StockSlot = {
  id: number;
  index: number;
  label: string;
  status: StockItemStatus;
  orderId: number | null;
  unitId: number | null;
  deliveredAtUtc: string | null;
};

// Information the buyer files for ONE seat of a shared account after delivery. `editable` is the server's
// word on whether they may still change it — it closes the moment staff review the seat.
export type SeatSubmission = {
  id: number;
  userId: number;
  orderId: number;
  unitId: number;
  seatIndex: number;
  seatLabel: string;
  productId: number;
  productName: string;
  orderCode: string;
  userName: string;
  imageId: string | null;
  text: string;
  // Rejected: staff turned it down, the text and picture were cleared, and the seat is the buyer's again.
  // NotFiled: nothing was ever sent — the row exists only to carry what staff did about the seat.
  status: "Pending" | "Reviewed" | "Rejected" | "NotFiled";
  editable: boolean;
  createdAtUtc: string;
  updatedAtUtc: string;
  reviewedBy: string | null;
  reviewedAtUtc: string | null;
  reviewNote: string | null;
  // Post-approval corrections: the allowance snapshotted from the plan, how many are spent, what's left.
  editLimit: number;
  editsUsed: number;
  editsLeft: number;
  // Earlier details this seat held, newest first — kept when the customer replaces them (e.g. a new device
  // after staff reopen the seat). A rejection wipes instead, so it leaves nothing here.
  history: SeatSubmissionVersion[];
  // Every action on the seat, oldest first: who did what, when (by = staff username; null = the customer).
  events: SeatSubmissionEvent[];
  // Staff handed the seat back for a correction and the buyer hasn't saved since — what puts it in «ثبت نشده‌ها».
  reopenedForEdit: boolean;
  // Warranty enforcement, staff-only: the two escalating warnings and the warranty itself.
  warningsSent: number;
  warning1AtUtc: string | null;
  warning2AtUtc: string | null;
  lastWarningText: string | null;
  revoked: boolean;
  revokedAtUtc: string | null;
  revokedBy: string | null;
  revokeReason: string | null;
  restoredAtUtc: string | null;
};

export type SeatSubmissionEvent = {
  atUtc: string;
  action: "submitted" | "edited" | "reviewed" | "reopened" | "rejected" | "warned" | "revoked" | "restored";
  by: string | null;
  note: string | null;
};

// One seat of one delivered account, as the admin panel lists it: the buyer, the block it is («A - 2») and the
// shared account it sits on, what was entered at checkout, and whatever was filed for it.
export type SeatRow = {
  orderId: number;
  orderCode: string;
  // The order's own state — a cancelled purchase is searchable but never chased.
  orderStatus: OrderStatus;
  userId: number;
  userName: string;
  userEmail: string | null;
  userPhone: string | null;
  unitId: number;
  unitIndex: number;
  unitCount: number;
  productId: number;
  productName: string;
  plan: string | null;
  seatIndex: number;
  seatLabel: string;
  // The shared account's own login — which account this block belongs to. Empty for a one-user delivery.
  accountUsername: string;
  deliveredAt: string | null;
  // A delivery recorded on the ORDER rather than on one of its accounts — how orders looked before a purchase
  // was split into accounts. unitId is 0 for these, and seat 0 addresses the whole thing.
  legacyOrderDelivery: boolean;
  collectsInfo: boolean;
  seatInfoHint: string;
  deviceInfo: OrderInputValue[];
  submission: SeatSubmission | null;
};

// A seat of the signed-in buyer's own orders that is out of warranty, with the reason they are shown.
export type SeatRevocation = {
  orderId: number;
  unitId: number;
  seatIndex: number;
  seatLabel: string;
  productId: number;
  productName: string;
  reason: string;
  revokedAtUtc: string | null;
};

export type SeatSubmissionVersion = {
  imageId: string | null;
  text: string;
  seatLabel: string;
  submittedAtUtc: string;
  status: "Pending" | "Reviewed" | "Rejected" | "NotFiled";
  reviewNote: string | null;
};

// Whether a delivered unit's service asks for seat info at all, plus what's already been filed for it.
export type SeatUnitInfo = {
  enabled: boolean;
  // The plan's own wording for what the buyer should send; empty falls back to a generic instruction.
  hint: string;
  submissions: SeatSubmission[];
};

// A multi-user inventory account, without its password — revealed one account at a time.
export type StockAccount = {
  id: number;
  productId: number;
  username: string;
  plan: string;
  planType: string;
  capacity: number;
  months: number;
  disabled: boolean;
  addedBy: string | null;
  addedAtUtc: string;
  slots: StockSlot[];
};

// A seat enriched with who holds it — for the inventory-management popup. Free seats have null order/customer.
export type StockManagedSlot = StockSlot & {
  orderCode: string | null;
  customer: string | null;
};

// An account for the popup: identity + capacity + per-status seat counters + every enriched seat.
export type StockManagedAccount = {
  id: number;
  productId: number;
  username: string;
  plan: string;
  planType: string;
  capacity: number;
  months: number;
  disabled: boolean;
  addedBy: string | null;
  addedAtUtc: string;
  available: number;
  reserved: number;
  delivered: number;
  disabled_: number;
  slots: StockManagedSlot[];
};

// One row of the waiting-for-inventory report: an order unit the pool couldn't fully seat yet.
export type StockWaitingOrder = {
  orderId: number;
  orderCode: string;
  customer: string;
  productId: number;
  productName: string;
  planType: string;
  months: number;
  needed: number;
  reserved: number;
  missing: number;
  date: string;
};

export type ProductInput = {
  name: string;
  categoryId: number;
  price: number;
  discountPercent: number;
  stock: number;
  isActive: boolean;
  featured: boolean;
  image: string;
  logo: string;
  listImage: string;
  gallery: string[];
  sku: string;
  description: string;
  warning: string;
  requiredLevel: number;
  telegramGuestSale: boolean;
  deliveryTemplate: string;
  priceUsd: number;
  features: ProductFeature[];
  faq: ProductFaq[];
  plans: ProductPlanInput[];
  v2RayCategoryId: number;
  wireGuardCategoryId: number;
};

export type User = {
  id: number;
  code: string;
  name: string;
  username: string;
  email: string;
  phone: string;
  avatar: string;
  role: UserRole;
  orders: number;
  totalSpent: number;
  wallet: number;
  verified: boolean;
  verificationLevel: number;
  emailVerified: boolean;
  blocked: boolean;
  joinedAt: string;
  note: string | null;
  // True only for the owner account (username matches PHONIX_OWNER_USERNAME). Gates owner-only areas like
  // the V2Ray panel settings.
  isOwner: boolean;
  // Labels staff put on this customer, used to address them as a group from the broadcast page.
  tags: string[];
};

export type AuthResult = { token: string; user: User };

// ── V2Ray panels (owner-only provisioning targets) ──────────────────────────────────────────────────
export type V2RayProvider = "Sanaei" | "Pasargad" | "Marzban" | "Alireza" | "TxUi";

export type V2RayProviderInfo = {
  provider: V2RayProvider;
  name: string;
  available: boolean;
};

// The password is intentionally absent; `hasPassword` is all the panel is told.
export type V2RayPanelInfo = {
  id: number;
  provider: V2RayProvider;
  url: string;
  username: string;
  hasPassword: boolean;
  enabled: boolean;
  createdAtUtc: string;
  lastCheckAtUtc: string;
  lastCheckOk: boolean;
  lastCheckError: string;
  inboundCount: number;
  hasApiToken: boolean;
  name: string;
  remark: string;
  flag: string;
  capacity: number;
  subDomain: string;
  subPort: number;
  subPath: string;
  subHttps: boolean;
};

export type V2RayPanelInput = {
  provider: V2RayProvider;
  url: string;
  username: string;
  password: string;
  // Preferred: a panel API token skips the panel's CSRF/session handshake entirely.
  apiToken: string;
  name: string;
  remark: string;
  flag: string;
  capacity: number;
  // The panel's subscription server runs on its own domain/port/path — this is the URL the customer's
  // client app is pointed at, and it cannot be derived from the panel URL.
  subDomain: string;
  subPort: number;
  subPath: string;
  subHttps: boolean;
};

// One inbound / location as the panel reports it.
export type V2RayInbound = {
  id: number;
  remark: string;
  protocol: string;
  port: number;
  enable: boolean;
  clientCount: number;
};

// ── V2Ray sales catalogue (separate from the ordinary product catalogue) ────────────────────────────
export type V2RayCategory = {
  id: number;
  name: string;
  icon: string;
  sortOrder: number;
  active: boolean;
  planCount: number;
};

export type V2RayCategoryInput = {
  name: string;
  icon: string;
  sortOrder: number;
  active: boolean;
};

export type V2RayPlan = {
  id: number;
  categoryId: number;
  title: string;
  description: string;
  panelId: number;
  inboundIds: number[];
  protocol: string;   // vless / vmess / trojan …
  network: string;    // tcp / ws / grpc …
  volumeGb: number;   // 0 = unlimited
  durationDays: number; // 0 = never expires
  ipLimit: number;    // 0 = unlimited
  quantity: number;   // sales cap; 0 = unlimited
  price: number;
  discountPercent: number;
  finalPrice: number;
  active: boolean;
  sortOrder: number;
  // How much of the cap is taken. Meaningless while quantity is 0.
  sold: number;
  soldOut: boolean;
};

// What the storefront may know about a V2Ray plan — no panel, no inbounds, no ids of the infrastructure.
export type V2RayPublicPlan = {
  id: number;
  title: string;
  description: string;
  protocol: string;
  network: string;
  volumeGb: number;
  durationDays: number;
  ipLimit: number;
  price: number;
  discountPercent: number;
  finalPrice: number;
};

export type V2RayPlanInput = {
  categoryId: number;
  title: string;
  description: string;
  panelId: number;
  inboundIds: number[];
  protocol: string;
  network: string;
  volumeGb: number;
  durationDays: number;
  ipLimit: number;
  quantity: number;
  price: number;
  discountPercent: number;
  active: boolean;
  sortOrder: number;
};

// ── WireGuard (W-UI) panels — owner-only, mirroring the V2Ray types above ─────────────────────────
export type WireGuardProvider = "WUi";

export type WireGuardProviderInfo = {
  provider: WireGuardProvider;
  name: string;
  available: boolean;
};

// Credentials are intentionally absent; `hasPassword` / `hasApiToken` are all the panel is told.
export type WireGuardPanelInfo = {
  id: number;
  provider: WireGuardProvider;
  url: string;
  username: string;
  hasPassword: boolean;
  hasApiToken: boolean;
  enabled: boolean;
  createdAtUtc: string;
  lastCheckAtUtc: string;
  lastCheckOk: boolean;
  lastCheckError: string;
  interfaceCount: number;
  panelVersion: string;
  name: string;
  remark: string;
  flag: string;
  capacity: number;
};

export type WireGuardPanelInput = {
  provider: WireGuardProvider;
  url: string;
  username: string;
  password: string;
  // Preferred: a `wui_…` access token is the credential W-UI means for machines.
  apiToken: string;
  name: string;
  remark: string;
  flag: string;
  capacity: number;
};

// One tunnel as W-UI reports it.
export type WireGuardInterface = {
  id: number;
  name: string;
  protocol: string;   // wireguard / openvpn
  mode: string;       // standard / amnezia (WireGuard only)
  listenPort: number;
  endpointHost: string;
  enabled: boolean;
  running: boolean;
  clients: number;
  devices: number;
  allocated: number;
  capacity: number;
  nodeName: string;
};

export type WireGuardCategory = {
  id: number;
  name: string;
  icon: string;
  sortOrder: number;
  active: boolean;
  planCount: number;
};

export type WireGuardCategoryInput = {
  name: string;
  icon: string;
  sortOrder: number;
  active: boolean;
};

export type WireGuardPlan = {
  id: number;
  categoryId: number;
  title: string;
  description: string;
  panelId: number;
  interfaceIds: number[];
  protocol: string;     // wireguard / amneziawg / openvpn
  volumeGb: number;     // 0 = unlimited
  durationDays: number; // 0 = never expires
  deviceLimit: number;  // ≥ 1
  quantity: number;     // sales cap; 0 = unlimited
  price: number;
  discountPercent: number;
  finalPrice: number;
  active: boolean;
  sortOrder: number;
  sold: number;
  soldOut: boolean;
};

export type WireGuardPublicPlan = {
  id: number;
  title: string;
  description: string;
  protocol: string;
  volumeGb: number;
  durationDays: number;
  deviceLimit: number;
  price: number;
  discountPercent: number;
  finalPrice: number;
};

export type WireGuardPlanInput = {
  categoryId: number;
  title: string;
  description: string;
  panelId: number;
  interfaceIds: number[];
  protocol: string;
  volumeGb: number;
  durationDays: number;
  deviceLimit: number;
  quantity: number;
  price: number;
  discountPercent: number;
  active: boolean;
  sortOrder: number;
};

export type LoginResult = {
  requiresTwoFactor: boolean;
  challengeToken: string | null;
  token: string | null;
  user: User | null;
};

export type TwoFactorStatus = { enabled: boolean };
export type TwoFactorSetup = { secret: string; otpAuthUri: string };

export type StaffMember = {
  id: number;
  code: string;
  name: string;
  username: string;
  email: string;
  role: UserRole;
  blocked: boolean;
  twoFactorEnabled: boolean;
  permissions: string[];
};

export type PermissionInfo = { key: string; title: string; group: string };

export type ChatMessage = {
  id: number;
  fromAdmin: boolean;
  authorName: string;
  body: string;
  createdAtUtc: string;
};

// The full thread as the staff inbox sees it, including support-side read state.
export type AdminChatThread = {
  id: number;
  userId: number;
  userName: string;
  status: "Open" | "Closed";
  createdAtUtc: string;
  lastMessageAtUtc: string;
  userReadUpTo: number;
  adminReadUpTo: number;
  messages: ChatMessage[];
};

// What the customer widget receives — mirrors the server's ChatThreadDto. Includes adminReadUpTo so the
// widget can show delivered/read ticks and a "support is responding" hint.
export type CustomerChatThread = AdminChatThread;

export type ConversationSummary = {
  id: number;
  userId: number;
  userName: string;
  status: string;
  lastMessageAtUtc: string;
  lastPreview: string;
  unread: number;
};

export type ReferralEarning = {
  referrerId: number;
  referredName: string;
  orderCode: string;
  orderAmount: number;
  commission: number;
  date: string;
};

export type ReferralReport = { totalEarned: number; referredCount: number; earnings: ReferralEarning[] };

export type DiscountType = "Percent" | "Fixed";

export type DiscountCode = {
  id: number;
  code: string;
  type: DiscountType;
  value: number;
  minOrder: number;
  maxDiscount: number;
  usageLimit: number;
  usedCount: number;
  isActive: boolean;
  expiresAt: string | null;
  // Products the code works on; empty = every product. When set, only those lines of the basket are discounted.
  productIds: number[];
  // Products of productIds narrowed to one of their plans. A product with no entry here keeps working on
  // all of its plans.
  planPicks: DiscountPlanPick[];
};

export type DiscountPlanPick = { productId: number; planId: number };

export type DiscountCodeInput = Omit<DiscountCode, "id" | "usedCount">;

export type DiscountResult = { valid: boolean; amount: number; finalTotal: number; message: string | null };

export type UserUpdateInput = Partial<{
  name: string;
  email: string;
  phone: string;
  role: UserRole;
  verified: boolean;
  blocked: boolean;
  note: string;
  verificationLevel: number;
  tags: string[];
}>;

export type WalletInput = { amount: number; reason?: string };

// Admin sidebar served by GET /api/admin/menu — role-filtered and badge-counted server-side.
export type AdminNavItem = { key: string; title: string; icon: string; route: string; comingSoon: boolean; badge: number };
export type AdminNavGroup = { key: string; title: string; items: AdminNavItem[] };

// Mirrors the backend PagedResult<T> (Dtos.cs) — totalPages is computed server-side.
export type PagedResult<T> = {
  items: T[];
  total: number;
  page: number;
  pageSize: number;
  totalPages: number;
};

export type PricingSettings = {
  referralCommissionPercent: number;
  vatPercent: number;
  gatewayFeePercent: number;
  cancellationPenaltyPercent: number;
  minWalletCharge: number;
  minWithdraw: number;
  subscriptionReminderHoursBefore: number;
  currency: string;
  showOriginalPrice: boolean;
};

export type Plan = {
  id: number;
  label: string;
  months: number;
  price: number;
  discountPercent: number;
  finalPrice: number;
  priceUsd: number;
};

export type PlanInput = {
  label: string;
  months: number;
  price: number;
  discountPercent: number;
  priceUsd?: number;
};

export type UsdRateInfo = {
  tomanPerUsd: number; // effective rate prices use
  nobitex: number; // last live value from Nobitex (0 if unavailable)
  manual: number; // admin-set manual rate
  auto: boolean; // true = use Nobitex (fallback to manual), false = always manual
  updatedAtUnixMs: number;
  lastError: string; // why the last auto-fetch failed (empty when ok)
};

export type HeroSlide = {
  id: number;
  title: string;
  description: string;
  image: string;
  logo: string;
  buttonText: string;
  buttonLink: string;
  // Premium hero extras — all optional; the slide renders fine when they're blank/null.
  eyebrow: string;
  badge: string;
  priceFrom: number | null;
  oldPrice: number | null;
  secondaryButtonText: string;
  secondaryButtonLink: string;
  accentColor: string;
  // Size multiplier for the accent glow halo; null → default 1×.
  accentScale: number | null;
  // Per-banner trust badges + the colour of their chip halo/icon (empty → falls back to accentColor).
  trust: TrustItem[];
  trustColor: string;
  sortOrder: number;
  isActive: boolean;
};

export type HomeCategory = {
  id: number;
  title: string;
  icon: string;
  href: string;
  iconClass: string;
  sortOrder: number;
  isActive: boolean;
};

export type Showcase = {
  id: number;
  name: string;
  image: string;
  logo: string | null;
  href: string;
  sortOrder: number;
  isActive: boolean;
};

export type BlogPost = {
  id: number;
  slug: string;
  tag: string;
  title: string;
  excerpt: string;
  content: string;
  date: string;
  image: string;
  featuredOnHome: boolean;
  sortOrder: number;
  isActive: boolean;
};

export type NavLinkItem = { label: string; href: string; hasMenu?: boolean };
export type StatItem = { value: string | null; label: string; icon: string | null };
export type TrustItem = { icon: string; label: string };
export type SocialLink = { label: string; icon: string; href: string };
export type FooterColumn = { title: string; links: NavLinkItem[] };
export type FooterContact = { phone: string; email: string; hours: string; address: string };
export type TrustSeal = { title: string; subtitle: string; link: string; enabled: boolean };

// One picture in the panel's image library. inLibrary: uploaded through the library (has a name); otherwise
// an image staff uploaded elsewhere (a product photo, a banner). inUse: something on the site shows it.
export type MediaItem = {
  id: string;
  url: string;
  name: string;
  size: number;
  uploadedBy: string;
  uploadedAtUtc: string;
  inLibrary: boolean;
  inUse: boolean;
};

// A how-to for buyers of one or more products: article-style text with pictures, plus uploaded videos. Shown in
// the buyer's orders once their payment is confirmed.
export type TutorialVideo = { id: string; name: string; size: number; url: string };
export type Tutorial = {
  id: number;
  title: string;
  body: string;
  productIds: number[];
  videos: TutorialVideo[];
  sortOrder: number;
  isActive: boolean;
  updatedAtUtc: string;
};
export type TutorialInput = {
  title: string;
  body: string;
  productIds: number[];
  videos: { id: string; name: string }[];
  sortOrder: number;
  isActive: boolean;
};

// The customer Telegram bot as the panel sees it — the token itself never comes back, only a hint of it.
export type CustomerBotStatus = {
  enabled: boolean;
  public: boolean;
  hasToken: boolean;
  tokenHint: string;
  username: string;
  linkedCount: number;
  polling: boolean;
  // The shop inside Telegram: on/off, where it opens (null when the site isn't https), and a saved change
  // Telegram didn't take.
  shop: boolean;
  shopUrl: string | null;
  warning: string | null;
  // How long the code mailed for linking stays valid, in minutes.
  codeMinutes: number;
  // Buying inside the bot: on/off, the card buyers are asked to pay to (null: none active), and how many
  // products can be picked there right now.
  sales: boolean;
  salesCard: string | null;
  salesProducts: number;
  // Running the shop from the bot: on/off, and how many staff accounts have linked their Telegram to use it.
  admin: boolean;
  staffLinked: number;
};

// The support bot's settings as the panel sees them (the token itself never comes back).
export type SupportBotStatus = {
  enabled: boolean;
  hasToken: boolean;
  tokenHint: string;
  username: string;
  chatId: string;
  polling: boolean;
};

// A customer's own link to the bot. available: staff have switched it on for customers and it is configured.
export type TelegramLinkStatus = {
  available: boolean;
  botUsername: string | null;
  linked: boolean;
  telegramUsername: string | null;
  notify: boolean;
  // The shop inside Telegram is on: inside it, the page offers to link that same Telegram.
  shop: boolean;
  // Where the link code is mailed (masked), and whether it can be: only a verified address gets one.
  email: string;
  emailVerified: boolean;
};

export type PromoBar = { enabled: boolean; emoji: string; text: string; buttonLabel: string; buttonLink: string };

export type SiteContent = {
  brand: { siteName: string; logoLine1: string; logoLine2: string; logo: string };
  header: {
    searchPlaceholder: string;
    cartLabel: string;
    cartLink: string;
    accountLabel: string;
    accountLink: string;
    navLinks: NavLinkItem[];
  };
  // The promo strip above the header. An empty buttonLabel hides the button; enabled=false hides the strip.
  promoBar: PromoBar;
  stats: StatItem[];
  sections: { categoriesTitle: string; bestSellersTitle: string; blogTitle: string };
  footer: {
    aboutTitle: string;
    aboutText: string;
    linksTitle: string;
    links: NavLinkItem[];
    columns: FooterColumn[];
    contact: FooterContact;
    trustSeals: TrustSeal[];
    socials: SocialLink[];
    copyright: string;
  };
  // The notice shown above the device-info box on a customer's order. A blank url hides it.
  seatInfoGuide: { text: string; linkText: string; url: string };
  blogAutoplaySeconds: number;
  testimonialsEnabled: boolean;
  testimonialsAutoplaySeconds: number;
};

export type AdvancedSettings = {
  metaTitle: string;
  metaDescription: string;
  metaKeywords: string;
  maintenanceMode: boolean;
  maintenanceTitle: string;
  maintenanceMessage: string;
  analyticsId: string;
  customHeadScript: string;
  terms: string;
};

// Admin audit trail (GET /api/admin/audit-logs). ActionType drives the row badge colour.
export type AuditAction = "Create" | "Update" | "Delete" | "Other";

export type AuditLog = {
  id: number;
  actionType: AuditAction;
  entity: string;
  entityId: string | null;
  actorId: number | null;
  actorName: string;
  actorRole: string;
  method: string;
  path: string;
  ip: string;
  statusCode: number;
  success: boolean;
  timestamp: string;
};

export type AuditLogPage = {
  items: AuditLog[];
  total: number;
  page: number;
  pageSize: number;
  totalPages: number;
};

// One outbound email as it was attempted. The body is never stored — delivery emails carry live
// credentials, so only recipient, subject and outcome are kept.
export type SentEmail = {
  id: number;
  to: string;
  subject: string;
  sentAt: string;
  success: boolean;
  error: string | null;
};

export type SentEmailPage = {
  items: SentEmail[];
  total: number;
  page: number;
  pageSize: number;
  totalPages: number;
  // How many of the retained attempts failed — the number worth surfacing to an admin.
  failed: number;
};

// Live process metrics for the dashboard server-status widget (GET /api/admin/server-status).
export type ServerStatus = {
  cpuPercent: number;
  ramUsedMb: number;
  ramTotalMb: number;
  uptimeDays: number;
  uptimeHours: number;
  uptimeMinutes: number;
  status: string;
};

// Business-continuity cluster status for the "مدیریت خوشه" admin page (GET /api/cluster/status).
export type ClusterStatus = {
  role: "Standalone" | "Primary" | "Standby" | "Recovering";
  clusterEnabled: boolean;
  nodeId: string;
  peerUrl: string | null;
  peerReachable: boolean;
  lastSyncUtc: string | null;
  lastPeerContactUtc: string | null;
  pendingCount: number;
  deadLetterCount: number;
  lastFailoverAtUtc: string | null;
  lastPromotedAtUtc: string | null;
  lastDemotedAtUtc: string | null;
  idBandApplied: boolean;
  dataEpoch: string | null;
  peerDataEpoch: string | null;
};

// One rolling diagnostic entry (GET /api/cluster/events) — role transitions, sync failures, config changes.
export type ClusterEvent = {
  atUtc: string;
  level: "info" | "warning" | "error" | "critical";
  message: string;
};

// One Serilog file surfaced by the admin "system logs" page (GET /api/admin/logs).
export type LogFile = {
  name: string;
  sizeBytes: number;
  lastModifiedUtc: string;
};

// A single parsed log entry shown in the in-page viewer.
export type LogLine = {
  timestamp: string;
  level: string;
  message: string;
  raw: string;
};

// The result of viewing/searching a log file (newest entries first; GET /api/admin/logs/view).
export type LogView = {
  name: string;
  totalMatches: number;
  returned: number;
  lines: LogLine[];
};

export type PaymentType = "Card" | "Crypto" | "Gateway";

export type PaymentMethod = {
  id: number;
  type: PaymentType;
  title: string;
  holder: string;
  value: string;
  network: string;
  sheba: string;
  accountNumber: string;
  instructions: string;
  feePercent: number;
  isActive: boolean;
  sortOrder: number;
};

export type PaymentMethodInput = Omit<PaymentMethod, "id">;

// The SMTP password is never sent to the browser — only whether one is stored. Same shape as
// MailboxSettings below, and for the same reason: a live credential has no business sitting in page memory
// and the devtools network log just so a form can render dots into a disabled input.
export type EmailSettings = {
  enabled: boolean;
  host: string;
  port: number;
  username: string;
  fromEmail: string;
  fromName: string;
  useSsl: boolean;
  hasPassword: boolean;
};

// Blank/omitted password means "keep the stored one".
export type EmailSettingsInput = Omit<EmailSettings, "hasPassword"> & { password?: string };

// ── Admin mailbox (inbound IMAP) ──────────────────────────────────────────────────────────────────
// Mirrors the records in Services/IMailboxService.cs. `uid` is the IMAP UID and is only unique WITHIN a
// folder, so every call that names a message names its folder too.
export type MailFolder = {
  name: string;
  title: string;
  kind: "inbox" | "sent" | "drafts" | "trash" | "spam" | "archive" | "other";
  total: number;
  unread: number;
};

export type MailAddress = { name: string; address: string };

export type MailSummary = {
  uid: number;
  subject: string;
  from: MailAddress;
  to: MailAddress[];
  date: string;
  preview: string;
  seen: boolean;
  flagged: boolean;
  answered: boolean;
  hasAttachments: boolean;
};

export type MailAttachment = { index: number; fileName: string; contentType: string; size: number };

export type MailMessage = {
  uid: number;
  subject: string;
  from: MailAddress;
  to: MailAddress[];
  cc: MailAddress[];
  date: string;
  textBody: string;
  // Sanitized server-side, and still rendered inside a sandboxed iframe — see the reading pane.
  htmlBody: string;
  hadRemoteContent: boolean;
  seen: boolean;
  flagged: boolean;
  messageId: string;
  references: string;
  attachments: MailAttachment[];
};

export type MailPage = {
  items: MailSummary[];
  total: number;
  page: number;
  pageSize: number;
  uidValidity: number;
};

// A topic thread: every inbound + outbound message sharing one party and normalized subject.
export type MailConversation = {
  id: string;
  subject: string;
  party: MailAddress;
  date: string;
  count: number;
  unread: number;
  preview: string;
  hasAttachments: boolean;
  flagged: boolean;
  lastFromCustomer: boolean;
};

export type MailThreadMessage = {
  folder: string;
  uid: number;
  fromCustomer: boolean;
  from: MailAddress;
  to: MailAddress[];
  date: string;
  textBody: string;
  htmlBody: string;
  hadRemoteContent: boolean;
  attachments: MailAttachment[];
  seen: boolean;
};

export type MailConversationDetail = {
  id: string;
  subject: string;
  party: MailAddress;
  replyFolder: string | null;
  replyUid: number | null;
  messages: MailThreadMessage[];
};

export type MailConversationPage = {
  items: MailConversation[];
  total: number;
  page: number;
  pageSize: number;
};

// The password is intentionally absent; `hasPassword` is all the panel is told about it.
export type MailboxSettings = {
  enabled: boolean;
  imapHost: string;
  imapPort: number;
  imapUseSsl: boolean;
  smtpHost: string;
  smtpPort: number;
  smtpUseSsl: boolean;
  username: string;
  address: string;
  displayName: string;
  hasPassword: boolean;
};

export type MailboxSettingsInput = Omit<MailboxSettings, "hasPassword"> & { password?: string };

// Bot tokens are never sent to the browser — a token IS the bot, and these bots can read the backup chat
// (the whole database), the receipts chat (customers' bank receipts) and press the approve buttons in the
// orders group. Only whether one is stored is exposed; chat ids stay visible, being addresses not secrets.
export type PaymentSettings = {
  telegramEnabled: boolean;
  telegramChatId: string;
  requireReceipt: boolean;
  autoApproveUnder: number;
  hasTelegramBotToken: boolean;
};

// The automatic card-to-card gateway (Resid). The two secrets are write-only: the panel is told whether
// they are set, never what they are, so an empty box on save means "keep the stored one".
export type ResidSettings = {
  enabled: boolean;
  baseUrl: string;
  apiId: string;
  paymentMethodId: number;
  forOrders: boolean;
  forWallet: boolean;
  ttlSeconds: number;
  maxAutoAmount: number;
  hasApiSecret: boolean;
  hasWebhookSecret: boolean;
  webhookUrl: string;
};

export type ResidSettingsInput = Omit<ResidSettings, "hasApiSecret" | "hasWebhookSecret" | "webhookUrl"> & {
  apiSecret?: string;
  webhookSecret?: string;
};

// What the checkout page needs to know before anyone signs in: which payment method is the gateway.
export type ResidMethod = {
  methodId: number;
  forOrders: boolean;
  forWallet: boolean;
  maxAutoAmount: number;
};

// What the buyer's page gets when a payment link is opened for them.
export type ResidStart = {
  transactionId: number;
  url: string;
  totalRial: number;
  totalToman: number;
  expiresAtUtc: string | null;
  maskedCard: string | null;
};

export type ResidPaymentStatus = {
  transactionId: number;
  txStatus: string;
  gatewayStatus: string | null;
  url: string | null;
  totalRial: number;
  expiresAtUtc: string | null;
};

export type PaymentSettingsInput = Omit<PaymentSettings, "hasTelegramBotToken"> & { telegramBotToken?: string };

export type TelegramSettings = {
  backupEnabled: boolean;
  alertsEnabled: boolean;
  receiptBotEnabled: boolean;
  // A third independent bot + chat: the orders group, where each purchased account is posted for fulfillment.
  orderBotEnabled: boolean;
  chatId: string;
  receiptChatId: string;
  orderChatId: string;
  intervalHours: number;
  lastBackupAtUtc: string | null;
  lastBackupError: string;
  hasBotToken: boolean;
  hasReceiptBotToken: boolean;
  hasOrderBotToken: boolean;
};

// Blank/omitted tokens mean "keep the stored ones".
export type TelegramSettingsInput = Omit<
  TelegramSettings,
  "hasBotToken" | "hasReceiptBotToken" | "hasOrderBotToken" | "lastBackupAtUtc" | "lastBackupError"
> & { botToken?: string; receiptBotToken?: string; orderBotToken?: string };

export type CommentStatus = "Pending" | "Approved" | "Rejected";

export type Comment = {
  id: number;
  productId: number;
  userName: string;
  body: string;
  rating: number;
  status: CommentStatus;
  parentId: number | null;
  isAdminReply: boolean;
  featuredOnHome: boolean;
  date: string;
};

export type CommentInput = {
  productId: number;
  body: string;
  rating: number;
  parentId?: number | null;
};

export type OrderStatus = "PendingApproval" | "Preparing" | "Completed" | "Cancelled";

export type OrderInputValue = {
  label: string;
  value: string;
  sensitive: boolean;
};

export type OrderItem = {
  productId: number;
  name: string;
  image: string;
  plan: string | null;
  unitPrice: number;
  quantity: number;
  lineTotal: number;
  customerInputs: OrderInputValue[];
  customerNote: string | null;
};

export type OrderUnit = {
  id: number;
  productId: number;
  name: string;
  image: string;
  plan: string | null;
  unitIndex: number;
  customerInputs: OrderInputValue[];
  customerNote: string | null;
  deliveryContent: string;
  delivered: boolean;
  deliveredAt: string | null;
  deliveredAtUtc: string | null;
  // Staff rejected this one account; the buyer was refunded its price after its share of the order discount.
  rejected: boolean;
  rejectionReason: string | null;
  rejectedAtUtc: string | null;
  refundedAmount: number;
  // Staff took this unit's seats back into the pool — an expired subscription, or an account reclaimed for
  // another reason. The order stays in the buyer's history; this account is simply over.
  endedAtUtc: string | null;
  endedReason: string | null;
  // The seat pool couldn't fully cover this unit yet; its held seats stay reserved until new stock completes it.
  waitingForInventory: boolean;
  handledBy: string | null;
  // Present when this unit was served by provisioning a V2Ray account; `token` opens its config page.
  v2Ray: OrderUnitV2Ray | null;
  // Present when this unit was served by creating a customer on a W-UI panel; `token` opens /wg/{token}.
  wireGuard: OrderUnitWireGuard | null;
};

export type OrderUnitWireGuard = {
  token: string;
  attempts: number;
  lastError: string | null;
  lastAttemptAtUtc: string | null;
  clientId: number;
  name: string;
  subUrl: string;
  protocol: string;
  volumeGb: number;
  durationDays: number;
  deviceLimit: number;
  expiresAtUtc: string | null;
  renewCount: number;
  lastRenewedAtUtc: string | null;
  panelDeletedAtUtc: string | null;
};

export type OrderUnitV2Ray = {
  // Empty on a renewal's own unit: the service is still reached through the original config link.
  token: string;
  // How provisioning is going, for the admin's fulfillment view: how many attempts, and why the last one
  // failed (empty once it succeeds).
  attempts: number;
  lastError: string | null;
  lastAttemptAtUtc: string | null;
  uuid: string;
  subUrl: string;
  protocol: string;
  network: string;
  volumeGb: number;
  durationDays: number;
  ipLimit: number;
  expiresAtUtc: string | null;
  renewCount: number;
  lastRenewedAtUtc: string | null;
  panelDeletedAtUtc: string | null;
};

// One share URI served by the subscription link.
export type V2RayConfigLine = {
  uri: string;
  remark: string;
  protocol: string;
  network: string;
};

// Why a service is not running, as the server decides it — the page renders from this rather than
// re-deriving a state from the numbers.
export type V2RayStatus = "active" | "expired" | "depleted" | "disabled" | "removed";

// One provisioned V2Ray account as the public config page sees it.
export type V2RayConfig = {
  name: string;
  uuid: string;
  server: string;
  flag: string;
  protocol: string;
  network: string;
  subUrl: string;
  subId: string;
  usedBytes: number;
  upBytes: number;
  downBytes: number;
  totalBytes: number;
  ipLimit: number;
  online: boolean;
  lastOnlineUtc: string | null;
  remainingDays: number | null;
  expiresAtUtc: string | null;
  createdAtUtc: string | null;
  status: V2RayStatus;
  active: boolean;
  // False when neither the panel nor the subscription link answered: the plan's own terms are shown instead.
  statsLive: boolean;
  renewCount: number;
  lastRenewedAtUtc: string | null;
  configs: V2RayConfigLine[];
};

// A plan this exact service can be renewed onto — same catalogue category and same server.
export type V2RayRenewalPlan = {
  id: number;
  title: string;
  description: string;
  volumeGb: number;
  durationDays: number;
  ipLimit: number;
  price: number;
  discountPercent: number;
  finalPrice: number;
};

export type V2RayRenewals = {
  renewable: boolean;
  // Why not, when `renewable` is false — shown as-is.
  reason: string;
  productId: number;
  productName: string;
  plans: V2RayRenewalPlan[];
};

// ── WireGuard config page (the W-UI twin of V2RayConfig) ───────────────────────────────────────────
// One device's configuration file as the panel hands it out; OpenVPN devices also carry credentials.
export type WireGuardProfile = {
  deviceId: number;
  deviceName: string;
  interfaceName: string;
  protocol: string;   // wireguard / amneziawg / openvpn
  filename: string;
  body: string;
  username: string;
  password: string;
};

export type WireGuardConfig = {
  name: string;
  server: string;
  flag: string;
  protocol: string;
  subUrl: string;
  subId: string;
  usedBytes: number;
  upBytes: number;
  downBytes: number;
  totalBytes: number;
  deviceLimit: number;
  onlineNow: number;
  remainingDays: number | null;
  expiresAtUtc: string | null;
  createdAtUtc: string | null;
  status: V2RayStatus;
  active: boolean;
  statsLive: boolean;
  renewCount: number;
  lastRenewedAtUtc: string | null;
  profiles: WireGuardProfile[];
};

export type WireGuardRenewalPlan = {
  id: number;
  title: string;
  description: string;
  volumeGb: number;
  durationDays: number;
  deviceLimit: number;
  price: number;
  discountPercent: number;
  finalPrice: number;
};

export type WireGuardRenewals = {
  renewable: boolean;
  reason: string;
  productId: number;
  productName: string;
  plans: WireGuardRenewalPlan[];
};

// When customers are warned that a service is running out, and how long an ended one survives on the panel.
export type V2RayAlertSettings = {
  enabled: boolean;
  expiryWarnHours: number;
  volumeWarnGb: number;
  deleteAfterExpiryHours: number;
};

export type OrderStatusHistory = {
  id: number;
  orderId: number;
  changedByUsername: string;
  fromStatus: OrderStatus;
  toStatus: OrderStatus;
  reason: string | null;
  changedAtUtc: string;
};

export type Order = {
  id: number;
  code: string;
  userId: number;
  userName: string;
  items: OrderItem[];
  units: OrderUnit[];
  subtotal: number;
  discountCode: string | null;
  discountAmount: number;
  walletPaid: number;
  vatAmount: number;
  feeAmount: number;
  total: number;
  status: OrderStatus;
  paymentMethod: string;
  receiptUrl: string | null;
  date: string;
  note: string | null;
  // 16-digit invoice number, present only once the order is completed (delivered).
  invoiceNumber: string | null;
  deliveryContent: string | null;
  deliveredAt: string | null;
  deliveredAtUtc: string | null;
  renewalReminderSentUtc: string | null;
  history: OrderStatusHistory[];
};

export type TicketStatus = "Open" | "Answered" | "Closed";
export type TicketPriority = "Low" | "Medium" | "High";

export type TicketMessage = { author: string; body: string; isAdmin: boolean; date: string; attachment?: string };

export type Ticket = {
  id: number;
  code: string;
  userId: number;
  userName: string;
  subject: string;
  department: string;
  priority: TicketPriority;
  attachment: string;
  status: TicketStatus;
  messages: TicketMessage[];
  date: string;
  // Set when the 24-hour idle sweep closed the ticket rather than support closing it deliberately. Such a
  // ticket still takes a reply, which reopens it; one support closed stays closed.
  autoClosedAtUtc: string | null;
};

export type OverviewStats = {
  revenue: number;
  ordersCount: number;
  pendingOrders: number;
  preparingOrders: number;
  completedOrders: number;
  usersCount: number;
  productsCount: number;
  openTickets: number;
  pendingComments: number;
  pendingKyc: number;
};

export type TopProductStat = { productId: number; name: string; image: string; sold: number; revenue: number };

// A signed quote of the basket's unit prices, held from the moment the buyer commits to paying until the
// order is placed, so the amount they were shown is the amount they are charged.
export type PriceLockQuote = {
  token: string;
  expiresInSeconds: number;
  lines: { productId: number; planId: number | null; unitPrice: number }[];
};

export type KycStatus = "Pending" | "Approved" | "Rejected";

export type KycRequest = {
  id: number;
  userId: number;
  fullName: string;
  nationalId: string;
  birthDate: string;
  cardImage: string;
  selfieImage: string;
  status: KycStatus;
  note: string | null;
  date: string;
};

export type KycInput = {
  fullName: string;
  nationalId: string;
  birthDate: string;
  cardImage: string;
  selfieImage: string;
};

export type TxStatus = "Pending" | "Approved" | "Rejected";

export type Transaction = {
  id: number;
  code: string;
  userId: number;
  userName: string;
  type: string;
  amount: number;
  status: TxStatus;
  method: string;
  receiptUrl: string | null;
  sourceCard: string | null;
  trackingNumber: string | null;
  paymentDate: string | null;
  description: string | null;
  approvedVia: string | null;
  date: string;
  note: string | null;
  // Set when this payment is being collected through the automatic gateway rather than a receipt.
  orderCode?: string | null;
  gatewayProvider?: string | null;
  gatewayStatus?: string | null;
  gatewayExpiresAtUtc?: string | null;
};

export type Notification = {
  id: number;
  title: string;
  body: string;
  link: string | null;
  isPublic: boolean;
  isRead: boolean;
  createdAtUtc: string;
};

export type AdminNotification = {
  id: number;
  userId: number | null;
  title: string;
  body: string;
  link: string | null;
  createdAtUtc: string;
  readBy: number[];
};

export type BankCardStatus = "Pending" | "Approved" | "Rejected";

export type BankCard = {
  id: number;
  userId: number;
  userName: string;
  cardNumber: string;
  holderName: string;
  cardImage: string;
  bank: string;
  sheba: string | null;
  status: BankCardStatus;
  note: string | null;
  date: string;
};

export type HeroSlideInput = Omit<HeroSlide, "id">;
export type HomeCategoryInput = Omit<HomeCategory, "id">;
export type ShowcaseInput = Omit<Showcase, "id">;
export type BlogPostInput = Omit<BlogPost, "id">;

// One billed line of a customer invoice.
export type InvoiceLine = {
  name: string;
  plan: string | null;
  quantity: number;
  unitPrice: number;
  lineTotal: number;
};

// A customer invoice. It bills what was DELIVERED: units cancelled from the order are refunded, so they are
// left off the lines entirely and reported only as a count and a refunded amount. Every figure is computed
// server-side so the invoice can never drift from the money that actually moved.
export type Invoice = {
  invoiceNumber: string | null;
  orderCode: string;
  customerName: string;
  customerCode: string | null;
  customerEmail: string | null;
  date: string;
  issuedAt: string | null;
  paymentMethod: string;
  lines: InvoiceLine[];
  subtotal: number;
  discountCode: string | null;
  discountAmount: number;
  vatAmount: number;
  feeAmount: number;
  total: number;
  excludedCount: number;
  excludedRefund: number;
};

// ── Panel broadcast (one message, many customers) ───────────────────────────────────────────────────
export type BroadcastSegment =
  | "All" | "Buyers" | "NonBuyers" | "WalletHolders" | "Verified" | "TelegramLinked" | "Tagged" | "Picked";

export type BroadcastAudience = { segment: BroadcastSegment; tags?: string[]; userIds?: number[] };
export type BroadcastChannels = { notification: boolean; email: boolean; ticket: boolean };
export type BroadcastPerson = { id: number; name: string; email: string; canEmail: boolean };
export type BroadcastPreview = { total: number; emailable: number; sample: BroadcastPerson[] };
// queued: the list was long enough that the tickets are being opened in the background, so `ticketed` is
// what will be opened rather than what already is.
export type BroadcastResult = { total: number; notified: number; ticketed: number; emailQueued: number; queued: boolean };
