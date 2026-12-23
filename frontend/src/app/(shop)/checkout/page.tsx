"use client";

import { useEffect, useState } from "react";
import Link from "next/link";
import { api } from "@/lib/api";
import { useAuth } from "@/lib/auth";
import { useCart, clearCart, removeFromCart, getCart, repriceCart } from "@/lib/cart";
import { formatToman, toFa } from "@/lib/format";
import type { PaymentMethod, BankCard, DiscountResult, Product, ProductPlan } from "@/lib/types";
import { CardToCardForm, emptyCardToCard, isCardToCardComplete, type CardToCardValue } from "@/components/account/CardToCardForm";
import PlanInfoForm, { emptyPlanInfoValue, isPlanInfoComplete, type PlanInfoValue } from "@/components/checkout/PlanInfoForm";

export default function CheckoutPage() {
  const { user, ready } = useAuth();
  const { items, total, ready: cartReady } = useCart();
  const [methods, setMethods] = useState<PaymentMethod[]>([]);
  const [methodId, setMethodId] = useState<number | null>(null);
  // Which payment method, if any, is the automatic gateway. Fetched publicly; a failure simply leaves
  // every method on the ordinary manual path, which is the safe way for this to go wrong.
  const [residMethodId, setResidMethodId] = useState(0);
  const [cards, setCards] = useState<BankCard[]>([]);
  const [pay, setPay] = useState<CardToCardValue>(emptyCardToCard);
  const [wallet, setWallet] = useState<number | null>(null);
  const [useWallet, setUseWallet] = useState(false);
  // VAT + global gateway-fee fallback come from pricing settings so the displayed payable matches the
  // amount the backend actually charges (it adds VAT on the discounted goods and applies the global
  // gateway fee when a method has none).
  const [vatPercent, setVatPercent] = useState(0);
  const [gatewayFeePercent, setGatewayFeePercent] = useState(0);
  const [emailVerified, setEmailVerified] = useState(true);
  const [resending, setResending] = useState(false);
  const [resent, setResent] = useState(false);
  const [resendError, setResendError] = useState("");
  const [placing, setPlacing] = useState(false);
  // What the buyer is being told while they wait. Going to the gateway means filing the order and then
  // reserving an amount at the gateway, and neither is instant — a button that only dims looks broken.
  const [handover, setHandover] = useState("");
  const [error, setError] = useState("");
  const [doneCode, setDoneCode] = useState("");
  const [donePaid, setDonePaid] = useState(false);
  // identity-level gate: the user's level + each product's required level (productId → requiredLevel).
  const [userLevel, setUserLevel] = useState(0);
  const [levelMap, setLevelMap] = useState<Record<number, number>>({});
  const [levelModal, setLevelModal] = useState(false);
  // full product catalog by id, so a cart line's plan (and its customer-input settings) can be resolved.
  const [productsById, setProductsById] = useState<Record<number, Product>>({});
  // customer-entered values for plans that collect info, keyed by cart line.
  const [infoData, setInfoData] = useState<Record<string, PlanInfoValue>>({});
  // Single aggregate acceptance of every product's rules. Each product's full rules were already shown and
  // accepted in the add-to-cart modal, so checkout only needs one final confirmation.
  const [rulesAccepted, setRulesAccepted] = useState(false);

  // Set when the basket was re-priced against the live catalogue on load (see the fetch effect).
  const [priceNotice, setPriceNotice] = useState("");
  // The signed quote this basket is priced from, and the instant it stops being good.
  const [priceLockToken, setPriceLockToken] = useState<string | null>(null);
  const [lockExpiresAt, setLockExpiresAt] = useState<number | null>(null);
  const [codeInput, setCodeInput] = useState("");
  const [discount, setDiscount] = useState<DiscountResult | null>(null);
  // The basket the applied code was validated against — see discountStale below.
  const [discountBasis, setDiscountBasis] = useState<string | null>(null);
  const [applyingCode, setApplyingCode] = useState(false);
  const [codeError, setCodeError] = useState("");

  // A code is validated against the basket it was typed into, and its finalTotal is a number for THAT
  // basket. Editing the basket afterwards used to leave that number on screen, quoting a discount the order
  // would never carry. Derived rather than cleared in an effect: the code stops counting the moment the
  // basket it was priced against no longer matches, and the buyer is told to re-apply it.
  //
  // Keyed on the lines, not just the total: a code can be limited to certain products, so swapping one item
  // for another at the same price changes what it is worth.
  const basketKey = items.map((i) => `${i.productId}:${i.planId ?? ""}:${i.quantity}:${i.price}`).join("|");
  const discountStale = discount !== null && discountBasis !== basketKey;
  const activeDiscount = discount?.valid && !discountStale ? discount : null;

  // goods after discount → VAT on the discounted goods → payable (mirrors the backend's PlaceOrder).
  const goodsTotal = activeDiscount ? activeDiscount.finalTotal : total;
  const vat = Math.round((goodsTotal * vatPercent) / 100);
  const payable = goodsTotal + vat;
  const walletBalance = wallet ?? 0;
  const walletUse = useWallet ? Math.min(walletBalance, payable) : 0;
  const remainder = payable - walletUse;
  const needsMethod = remainder > 0;
  // The buyer picked the gateway: they choose their card here and pay on the gateway's own page, so this
  // checkout asks for no receipt and files the order waiting on the gateway's confirmation.
  const viaGateway = needsMethod && residMethodId > 0 && methodId === residMethodId;
  const selectedMethod = methods.find((m) => m.id === methodId);
  // a method's own fee wins; otherwise the global gateway fee applies — exactly as the backend does.
  const feePercent = needsMethod
    ? (selectedMethod?.feePercent ?? 0) > 0
      ? selectedMethod?.feePercent ?? 0
      : gatewayFeePercent
    : 0;
  const fee = Math.round((remainder * feePercent) / 100);
  const finalPayable = remainder + fee;

  // cart lines whose product needs a higher identity level than the user currently has.
  const overLevelItems = items.filter((i) => (levelMap[i.productId] ?? 1) > userLevel);

  // resolve a cart line's plan and its per-plan customer-input settings. Info is captured PER ACCOUNT, so a
  // line with quantity 2 has two keyed entries (unit 0 and unit 1).
  const lineKey = (productId: number, planId?: number | null) => `${productId}:${planId ?? ""}`;
  const unitKey = (productId: number, planId: number | null | undefined, unit: number) =>
    `${lineKey(productId, planId)}#${unit}`;
  const planFor = (productId: number, planId?: number | null): ProductPlan | undefined =>
    planId == null ? undefined : productsById[productId]?.plans.find((p) => p.id === planId);
  const infoLines = items.filter((i) => planFor(i.productId, i.planId)?.collectsInfo);
  const infoValueFor = (productId: number, planId: number | null | undefined, unit: number): PlanInfoValue =>
    infoData[unitKey(productId, planId, unit)] ?? emptyPlanInfoValue();
  const setInfoValueFor = (productId: number, planId: number | null | undefined, unit: number, v: PlanInfoValue) =>
    setInfoData((d) => ({ ...d, [unitKey(productId, planId, unit)]: v }));
  const infoIncomplete = infoLines.some((i) => {
    const pl = planFor(i.productId, i.planId)!;
    return Array.from({ length: i.quantity }).some(
      (_, u) => !isPlanInfoComplete(pl, infoValueFor(i.productId, i.planId, u)),
    );
  });

  // whether any cart line carries rules → a single aggregate acceptance is required before ordering.
  const rulesRequired = items.some((i) => (planFor(i.productId, i.planId)?.rules ?? "").trim().length > 0);
  const rulesIncomplete = rulesRequired && !rulesAccepted;

  const patchPay = (p: Partial<CardToCardValue>) => setPay((cur) => ({ ...cur, ...p }));

  useEffect(() => {
    (async () => {
      try {
        const [m, me, pricing, gate] = await Promise.all([
          api.paymentMethods.list(),
          api.account.me().catch(() => null),
          api.pricing.getSettings().catch(() => null),
          api.resid.method().catch(() => null),
        ]);
        setMethods(m.filter((x) => x.isActive));
        if (gate?.forOrders) setResidMethodId(gate.methodId);
        if (pricing) {
          setVatPercent(pricing.vatPercent);
          setGatewayFeePercent(pricing.gatewayFeePercent);
        }
        if (me) {
          setWallet(me.wallet);
          setEmailVerified(me.emailVerified);
          setUserLevel(me.verificationLevel);
          const myCards = await api.cards.forUser(me.id).catch(() => [] as BankCard[]);
          const approved = myCards.filter((c) => c.status === "Approved");
          setCards(approved);
          setPay((cur) => (cur.cardId === null && approved[0] ? { ...cur, cardId: approved[0].id } : cur));
        }
        // no auto-selection of a method: when a remainder is due the buyer consciously picks one.
      } catch {
        // ignore
      }
    })();
  }, []);

  // ── Live prices, then a lock ────────────────────────────────────────────────────────────────────────
  //
  // USD-priced products follow a rate the server refreshes every 30 seconds, so while the buyer is still
  // deciding, this page keeps up with it: an open checkout must never show a price the shop has stopped
  // charging. Each pass also asks the server to QUOTE the basket and sign the quote (api.orders.priceLock).
  //
  // The moment they commit to paying — picking the method is what reveals the destination card and the exact
  // figure to transfer — the refreshing stops and the held quote becomes the price. That matters because
  // card-to-card has them pay BEFORE the order exists: they read an amount, go to their banking app, come
  // back with a receipt. Without the lock the order would be filed at whatever the rate said on their return,
  // which is not the amount they transferred. The token travels with the order and the server files it at
  // exactly these prices.
  const paymentCommitted = needsMethod && methodId !== null;

  useEffect(() => {
    if (paymentCommitted) return; // committed: the amount the buyer is about to transfer must not move
    let alive = true;

    async function sync() {
      if (typeof document !== "undefined" && document.hidden) return;
      const prods = await api.products.list().catch(() => null);
      if (!prods || !alive) return;
      setLevelMap(Object.fromEntries(prods.map((p) => [p.id, p.requiredLevel])));
      setProductsById(Object.fromEntries(prods.map((p) => [p.id, p])));

      const lines = getCart().map((i) => ({ productId: i.productId, planId: i.planId ?? null }));
      if (lines.length === 0) return;
      const quote = await api.orders.priceLock(lines).catch(() => null);
      if (!quote || !alive) return;
      setPriceLockToken(quote.token);
      setLockExpiresAt(Date.now() + quote.expiresInSeconds * 1000);

      // The quote is the authority: the basket is re-priced from it, so what is displayed and what the
      // server will charge are the same numbers by construction.
      const quoted = new Map(quote.lines.map((l) => [`${l.productId}:${l.planId ?? ""}`, l.unitPrice]));
      const moved = repriceCart((line) => quoted.get(`${line.productId}:${line.planId ?? ""}`) ?? null);
      if (moved.length > 0 && alive)
        setPriceNotice(
          moved.length === 1
            ? `قیمت «${moved[0].name}» به‌روز شد: ${formatToman(moved[0].from)} ← ${formatToman(moved[0].to)}`
            : `قیمت ${toFa(moved.length)} مورد از سبد شما به‌روز شد.`,
        );
    }

    sync();
    const id = setInterval(sync, 30_000);
    // A tab in the background is skipped above; sync it the instant the buyer looks at it again rather than
    // showing them a price from whenever they wandered off.
    const onWake = () => sync();
    window.addEventListener("focus", onWake);
    document.addEventListener("visibilitychange", onWake);
    return () => {
      alive = false;
      clearInterval(id);
      window.removeEventListener("focus", onWake);
      document.removeEventListener("visibilitychange", onWake);
    };
  }, [paymentCommitted]);

  // Counts the held quote down while the buyer is away paying, so the page can say how long the amount is
  // good for and stop them placing against a quote that has run out.
  const [nowTick, setNowTick] = useState<number | null>(null);
  useEffect(() => {
    if (!paymentCommitted) { setNowTick(null); return; }
    setNowTick(Date.now());
    const id = setInterval(() => setNowTick(Date.now()), 1000);
    return () => clearInterval(id);
  }, [paymentCommitted]);

  const lockSecondsLeft = nowTick && lockExpiresAt ? Math.max(0, Math.round((lockExpiresAt - nowTick) / 1000)) : null;
  const lockExpired = lockSecondsLeft !== null && lockSecondsLeft === 0;

  // Re-quotes the basket and shows what it costs now. Used when the held quote runs out: the buyer sees the
  // new amount and decides, rather than paying one figure and having the order filed at another.
  async function requote(): Promise<boolean> {
    const lines = getCart().map((i) => ({ productId: i.productId, planId: i.planId ?? null }));
    if (lines.length === 0) return false;
    const quote = await api.orders.priceLock(lines).catch(() => null);
    if (!quote) return false;
    setPriceLockToken(quote.token);
    setLockExpiresAt(Date.now() + quote.expiresInSeconds * 1000);
    const quoted = new Map(quote.lines.map((l) => [`${l.productId}:${l.planId ?? ""}`, l.unitPrice]));
    const moved = repriceCart((line) => quoted.get(`${line.productId}:${line.planId ?? ""}`) ?? null);
    if (moved.length > 0)
      setPriceNotice(
        moved.length === 1
          ? `قیمت «${moved[0].name}» به‌روز شد: ${formatToman(moved[0].from)} ← ${formatToman(moved[0].to)}`
          : `قیمت ${toFa(moved.length)} مورد از سبد شما به‌روز شد.`,
      );
    return moved.length === 0;
  }

  // once the user removes every over-level item, dismiss the upgrade modal automatically.
  useEffect(() => {
    if (levelModal && overLevelItems.length === 0) setLevelModal(false);
  }, [levelModal, overLevelItems.length]);


  async function applyCode() {
    const code = codeInput.trim();
    if (!code) return;
    setApplyingCode(true);
    setCodeError("");
    try {
      const lines = items.map((i) => ({ productId: i.productId, lineTotal: i.price * i.quantity, planId: i.planId ?? null }));
      const result = await api.discounts.validate(code, total, lines);
      if (result.valid) {
        setDiscount(result);
        setDiscountBasis(basketKey);   // what it was priced against; the basket must still match at checkout
      } else {
        setDiscount(null);
        setDiscountBasis(null);
        setCodeError(result.message ?? "کد تخفیف نامعتبر است.");
      }
    } catch {
      setCodeError("خطا در بررسی کد تخفیف");
    } finally {
      setApplyingCode(false);
    }
  }

  function removeCode() {
    setDiscount(null);
    setDiscountBasis(null);
    setCodeInput("");
    setCodeError("");
  }

  async function resendVerification() {
    setResending(true);
    setResendError("");
    try {
      await api.auth.resendVerification();
      setResent(true);
    } catch (e) {
      // A silent failure here is particularly bad: the buyer is stuck at checkout waiting for an email that
      // was never sent, with nothing on screen to say so.
      setResendError(e instanceof Error ? e.message : "ارسال ایمیل تأیید ناموفق بود؛ دوباره تلاش کنید.");
    } finally {
      setResending(false);
    }
  }

  async function placeOrder() {
    if (!user || items.length === 0) return;
    // identity-level gate: if any cart item needs a higher level, show the upgrade/remove modal.
    if (overLevelItems.length > 0) {
      setLevelModal(true);
      return;
    }
    // every required per-plan field must be filled before the order can be placed.
    if (infoIncomplete) {
      setError("لطفاً اطلاعات موردنیاز سرویس را کامل کنید.");
      return;
    }
    // the aggregate rules acceptance must be checked when any product carries rules.
    if (rulesIncomplete) {
      setError("برای ثبت سفارش، پذیرش قوانین محصولات را تأیید کنید.");
      return;
    }
    // a remainder is due → the buyer must pick a method and complete the card-to-card payment (card,
    // tracking, date, receipt) before the order can be filed; staff then verify and approve it.
    if (needsMethod) {
      if (methodId === null) {
        setError("یک روش پرداخت برای مبلغ باقیمانده انتخاب کنید.");
        return;
      }
      if (viaGateway ? pay.cardId === null : !isCardToCardComplete(pay)) {
        setError(viaGateway
          ? "کارتی که از آن پرداخت می‌کنید را انتخاب کنید."
          : "اطلاعات پرداخت باقیمانده (کارت، شماره پیگیری، تاریخ و فیش) را کامل کنید.");
        return;
      }
    }
    // The held quote has run out. Re-quote first: if the amount moved, the buyer must see the new figure and
    // press again — never file an order for more than the sum they were shown and may already have transferred.
    if (lockExpired) {
      setPlacing(true);
      const unchanged = await requote();
      setPlacing(false);
      if (!unchanged) {
        setError("مدت اعتبار مبلغ به پایان رسید و قیمت‌ها به‌روز شد. مبلغ جدید را ببینید و دوباره ثبت سفارش را بزنید.");
        return;
      }
    }

    setPlacing(true);
    setError("");
    if (viaGateway) setHandover("در حال ثبت سفارش...");
    try {
      const methodLabel = selectedMethod?.title ?? "نامشخص";
      const paymentMethod = remainder === 0 ? "کیف پول" : walletUse > 0 ? `کیف پول + ${methodLabel}` : methodLabel;
      const order = await api.orders.place({
        items: items.map((i) => {
          const pl = planFor(i.productId, i.planId);
          // A renewal is pinned to one service; the server enforces the same rule and rejects anything else.
          const renewToken = i.renewToken ?? null;
          const quantity = renewToken ? 1 : i.quantity;
          if (!pl?.collectsInfo) return { productId: i.productId, quantity, planId: i.planId ?? null, renewToken };
          // one entry per account purchased on this line
          const units = Array.from({ length: quantity }).map((_, u) => {
            const v = infoValueFor(i.productId, i.planId, u);
            const inputs = pl.inputFields
              .map((f) => ({ label: f.label, value: (v.values[f.label] ?? "").trim() }))
              .filter((x) => x.value.length > 0);
            const note = pl.allowNotes ? v.note.trim() || null : null;
            return { inputs, note };
          });
          return { productId: i.productId, quantity, planId: i.planId ?? null, units, renewToken };
        }),
        paymentMethod,
        fromWallet: useWallet,
        discountCode: activeDiscount ? codeInput.trim() : null,
        paymentMethodId: needsMethod ? methodId : null,
        cardId: needsMethod ? pay.cardId : null,
        receiptUrl: needsMethod && !viaGateway ? pay.receiptUrl : null,
        trackingNumber: needsMethod && !viaGateway ? pay.tracking.trim() : null,
        paymentDate: needsMethod && !viaGateway ? pay.payDate.trim() : null,
        gateway: viaGateway,
        priceLockToken,
        description: needsMethod ? pay.desc.trim() || null : null,
      });
      // The order is filed; through the gateway the buyer now goes off to pay for it. The cart is cleared
      // first either way — the order exists, and a failure to reserve the link is recoverable from their
      // orders page, where the payment is waiting with a button to try again.
      clearCart();
      if (viaGateway) {
        setHandover("در حال اتصال به درگاه پرداخت...");
        try {
          const link = await api.resid.startForOrder(order.code);
          setHandover("در حال انتقال به صفحه‌ی پرداخت...");
          window.location.href = link.url;
          return;
        } catch (e) {
          setHandover("");
          setDoneCode(order.code);
          setDonePaid(false);
          setError(e instanceof Error ? e.message : "ورود به درگاه ممکن نشد. از بخش سفارش‌ها دوباره تلاش کنید.");
          return;
        }
      }
      // wallet covered the whole order → already paid; otherwise the payment is now pending review.
      setDonePaid(order.status === "Preparing");
      setDoneCode(order.code);
    } catch (e) {
      setHandover("");
      setError(e instanceof Error ? e.message : "خطا در ثبت سفارش");
      setPlacing(false);
    }
  }

  if (doneCode) {
    return (
      <div className="mx-auto max-w-[640px] px-5 py-20 text-center">
        <div className="mx-auto mb-4 grid h-16 w-16 place-items-center rounded-full bg-emerald-500/15 text-3xl text-emerald-500">✓</div>
        <h1 className="text-2xl font-bold text-[var(--hl-ink)]">سفارش شما ثبت شد</h1>
        <p className="mt-2 text-sm leading-7 text-[var(--hl-ink-2)]">
          شماره سفارش: <span className="font-mono text-[var(--hl-ink)]">{doneCode}</span>
          <br />
          {donePaid
            ? "مبلغ از کیف پول شما کسر شد و سفارش به مرحله‌ی آماده‌سازی رفت."
            : "سفارش شما ثبت شد و رسید پرداخت شما در انتظار تأیید پشتیبانی است؛ پس از تأیید، سفارش به مرحله‌ی آماده‌سازی می‌رود."}
        </p>
        <Link href="/account/orders" className="mt-6 inline-block rounded-xl bg-gradient-to-l from-[#ff7a2e] to-[#f0392c] px-8 py-3 text-sm font-bold text-white transition hover:brightness-110">
          مشاهده سفارش‌های من
        </Link>
      </div>
    );
  }

  if (ready && !user) {
    return (
      <div className="mx-auto max-w-[640px] px-5 py-20 text-center">
        <h1 className="text-2xl font-bold text-[var(--hl-ink)]">ابتدا وارد شوید</h1>
        <p className="mt-2 text-sm text-[var(--hl-ink-2)]">برای ثبت سفارش باید وارد حساب کاربری خود شوید.</p>
        <Link href="/login" className="mt-6 inline-block rounded-xl bg-gradient-to-l from-[#ff7a2e] to-[#f0392c] px-8 py-3 text-sm font-bold text-white transition hover:brightness-110">
          ورود / ثبت‌نام
        </Link>
      </div>
    );
  }

  if (cartReady && items.length === 0) {
    return (
      <div className="mx-auto max-w-[640px] px-5 py-20 text-center">
        <h1 className="text-2xl font-bold text-[var(--hl-ink)]">سبد خرید خالی است</h1>
        <Link href="/products" className="mt-6 inline-block rounded-xl bg-gradient-to-l from-[#ff7a2e] to-[#f0392c] px-8 py-3 text-sm font-bold text-white transition hover:brightness-110">
          مشاهده محصولات
        </Link>
      </div>
    );
  }

  return (
    <div className="mx-auto max-w-[900px] px-5 pb-20 pt-10">
      <h1 className="mb-6 text-2xl font-bold text-[var(--hl-ink)]">پرداخت و ثبت سفارش</h1>

      <div className="grid gap-6 lg:grid-cols-[1fr_320px]">
        <div className="space-y-6">
          <div className="rounded-2xl border border-[var(--hl-border)] hl-card p-5">
            <h3 className="mb-4 text-lg font-bold text-[var(--hl-ink)]">اقلام سفارش</h3>
            <div className="space-y-3">
              {items.map((i) => (
                <div key={`${i.productId}:${i.planId ?? ""}:${i.renewToken ?? ""}`} className="flex items-center gap-3">
                  <img loading="lazy" decoding="async" src={i.image || undefined} alt={i.name} className="h-11 w-11 rounded-lg object-cover" />
                  <span className="flex-1 text-sm text-[var(--hl-ink-2)]">
                    {i.name} × {i.quantity}
                    {i.plan && <span className="text-[var(--hl-muted)]"> · {i.plan}</span>}
                  </span>
                  <span className="text-sm text-[var(--hl-ink-2)]">{formatToman(i.price * i.quantity)}</span>
                </div>
              ))}
            </div>
          </div>

          {/* The info forms are gated behind the identity-level check: the customer must first raise their
              account to the required level, and only then enter the service info for the order. */}
          {overLevelItems.length === 0 && infoLines.flatMap((i) =>
            Array.from({ length: i.quantity }).map((_, u) => (
              <PlanInfoForm
                key={unitKey(i.productId, i.planId, u)}
                title={`${i.name}${i.plan ? ` · ${i.plan}` : ""}${i.quantity > 1 ? ` — اکانت ${u + 1}` : ""}`}
                plan={planFor(i.productId, i.planId)!}
                value={infoValueFor(i.productId, i.planId, u)}
                onChange={(v) => setInfoValueFor(i.productId, i.planId, u, v)}
              />
            )),
          )}

          <div className="rounded-2xl border border-[var(--hl-border)] hl-card p-5">
            <h3 className="mb-4 text-lg font-bold text-[var(--hl-ink)]">روش پرداخت</h3>

            {overLevelItems.length > 0 ? (
              /* identity-level gate: hide every payment destination (card number, wallet
                 address, gateway) until the account reaches the level the cart requires. */
              <div className="space-y-4">
                <div className="rounded-xl border border-amber-500/30 bg-amber-500/[0.08] p-4">
                  <p className="font-bold text-amber-600">نیاز به ارتقای سطح حساب</p>
                  <p className="mt-1 text-sm leading-7 text-amber-700">
                    {overLevelItems.length === 1 ? (
                      <>
                        محصول <span className="font-bold text-amber-800">«{overLevelItems[0].name}»</span> برای سطح فعلی حساب شما قابل خرید نیست.
                      </>
                    ) : (
                      "محصول‌های زیر برای سطح فعلی حساب شما قابل خرید نیستند."
                    )}{" "}
                    تا زمانی که سطح حساب خود را ارتقا ندهید، اطلاعات پرداخت (شماره کارت، آدرس کیف پول و درگاه) نمایش داده نمی‌شود. {overLevelItems.length === 1 ? "این محصول را" : "این محصول‌ها را"} از سبد حذف کنید یا سطح حساب خود را ارتقا دهید.
                  </p>
                </div>
                <ul className="space-y-2">
                  {overLevelItems.map((i) => (
                    <li key={`${i.productId}:${i.planId ?? ""}:${i.renewToken ?? ""}`} className="flex items-center justify-between gap-3 rounded-xl border border-[var(--hl-border)] bg-[var(--hl-border)]/20 px-4 py-2.5">
                      <div className="flex min-w-0 items-center gap-3">
                        <img loading="lazy" decoding="async" src={i.image || undefined} alt={i.name} className="h-9 w-9 rounded-lg object-cover" />
                        <span className="truncate text-sm text-[var(--hl-ink-2)]">{i.name}</span>
                      </div>
                      <button
                        onClick={() => removeFromCart(i.productId, i.planId ?? null, i.renewToken ?? null)}
                        className="shrink-0 rounded-lg border border-rose-500/40 px-3 py-1.5 text-xs font-bold text-rose-500 transition hover:bg-rose-500/10"
                      >
                        حذف از سبد
                      </button>
                    </li>
                  ))}
                </ul>
                <Link href="/account/kyc" className="grid h-11 place-items-center rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] text-sm font-bold text-white transition hover:brightness-110">
                  ارتقای سطح حساب
                </Link>
              </div>
            ) : (
              <>
            {wallet !== null && walletBalance > 0 && (
              <button
                type="button"
                onClick={() => setUseWallet((v) => !v)}
                className={`mb-3 flex w-full items-center gap-3 rounded-xl border px-4 py-3 text-right transition ${useWallet ? "border-[#ef233c]/50 bg-[#ef233c]/10" : "border-[var(--hl-border)] hover:bg-[var(--hl-border)]/40"}`}
              >
                <span className={`relative h-6 w-11 shrink-0 rounded-full transition ${useWallet ? "bg-[#ef233c]" : "bg-[var(--hl-border)]"}`}>
                  <span className={`absolute top-0.5 h-5 w-5 rounded-full hl-card transition-all ${useWallet ? "right-0.5" : "right-[22px]"}`} />
                </span>
                <span className="flex-1">
                  <span className="block text-sm font-bold text-[var(--hl-ink)]">استفاده از موجودی کیف پول</span>
                  <span className="block text-xs text-[var(--hl-muted)]">موجودی: {formatToman(walletBalance)}</span>
                </span>
                {useWallet && walletUse > 0 && <span className="text-xs font-bold text-emerald-500">− {formatToman(walletUse)}</span>}
              </button>
            )}

            {needsMethod ? (
              <div className="space-y-4">
                <div className="space-y-2">
                  <p className="text-xs text-[var(--hl-muted)]">{walletUse > 0 ? "مبلغ باقیمانده را با یکی از روش‌های زیر پرداخت کنید:" : "روش پرداخت را انتخاب کنید:"}</p>
                  {methods.length === 0 ? (
                    <p className="text-sm text-[var(--hl-muted)]">روش پرداختی تعریف نشده است.</p>
                  ) : (
                    methods.map((m) => (
                      <label key={m.id} className={`flex cursor-pointer items-center gap-3 rounded-xl border px-4 py-3 transition ${methodId === m.id ? "border-[#ef233c]/50 bg-[#ef233c]/10" : "border-[var(--hl-border)] hover:bg-[var(--hl-border)]/40"}`}>
                        <input type="radio" name="method" checked={methodId === m.id} onChange={() => setMethodId(m.id)} className="accent-[#ef233c]" />
                        <div>
                          <p className="text-sm font-bold text-[var(--hl-ink)]">{m.title}</p>
                          {m.instructions && <p className="text-xs text-[var(--hl-muted)]">{m.instructions}</p>}
                        </div>
                      </label>
                    ))
                  )}
                </div>

                {/* The buyer transfers the money before the order exists, so from here the figure is fixed and
                    says for how long. Letting it drift would file the order for a sum they never paid. */}
                {selectedMethod && lockSecondsLeft !== null && (
                  lockExpired ? (
                    <div className="rounded-xl border border-amber-500/30 bg-amber-500/10 px-4 py-3 text-xs leading-6 text-amber-600 dark:text-amber-400">
                      مهلت این مبلغ به پایان رسید. با زدن «ثبت سفارش» مبلغ به‌روز می‌شود؛ اگر تغییری کرده باشد، رقم جدید را می‌بینید و قبل از واریز می‌توانید تصمیم بگیرید.
                    </div>
                  ) : (
                    <div className="rounded-xl border border-emerald-500/25 bg-emerald-500/[0.07] px-4 py-3 text-xs leading-6 text-emerald-700 dark:text-emerald-400">
                      مبلغ این سفارش برای شما ثابت شد — تا {toFa(Math.ceil(lockSecondsLeft / 60))} دقیقه‌ی دیگر
                      دقیقاً همین مبلغ ثبت می‌شود، حتی اگر نرخ دلار در این فاصله تغییر کند. همین رقم را واریز کنید.
                    </div>
                  )
                )}

                {selectedMethod && (
                  <CardToCardForm
                    destMethod={selectedMethod}
                    cards={cards}
                    amountSlot={
                      <div className="flex items-center justify-between rounded-xl border border-[var(--hl-border)] bg-[var(--hl-border)]/20 px-4 py-3 text-sm">
                        <span className="text-[var(--hl-ink-2)]">مبلغ قابل پرداخت</span>
                        <span className="font-bold text-emerald-500">{formatToman(finalPayable)}</span>
                      </div>
                    }
                    value={pay}
                    onChange={patchPay}
                    onError={setError}
                    gateway={viaGateway}
                  />
                )}
              </div>
            ) : (
              <div className="rounded-xl border border-emerald-500/30 bg-emerald-500/10 px-4 py-3 text-sm text-emerald-600">
                کل مبلغ از کیف پول شما پرداخت می‌شود.
              </div>
            )}
              </>
            )}
          </div>
        </div>

        <div className="h-fit rounded-2xl border border-[var(--hl-border)] hl-card p-6">
          <div className="mb-4">
            <label className="mb-2 block text-sm font-bold text-[var(--hl-ink)]">کد تخفیف</label>
            {activeDiscount ? (
              <div className="flex items-center justify-between rounded-xl border border-emerald-500/40 bg-emerald-500/10 px-4 py-3">
                <span className="font-mono text-sm font-bold text-emerald-500" dir="ltr">{codeInput.trim().toUpperCase()}</span>
                <button onClick={removeCode} className="text-xs font-bold text-[var(--hl-ink-2)] transition hover:text-rose-500">حذف</button>
              </div>
            ) : (
              <div className="flex gap-2">
                <input
                  value={codeInput}
                  onChange={(e) => setCodeInput(e.target.value)}
                  dir="ltr"
                  placeholder="مثلاً WELCOME10"
                  className="h-11 flex-1 rounded-xl border border-[var(--hl-border)] hl-card px-3 text-left text-sm text-[var(--hl-ink)] outline-none transition focus:border-[#f0392c] placeholder:text-[var(--hl-muted)]"
                />
                <button
                  onClick={applyCode}
                  disabled={applyingCode || !codeInput.trim()}
                  className="h-11 shrink-0 rounded-xl border border-[var(--hl-border)] px-4 text-sm font-bold text-[var(--hl-ink-2)] transition hover:bg-[var(--hl-border)]/40 disabled:opacity-50"
                >
                  {applyingCode ? "..." : "اعمال"}
                </button>
              </div>
            )}
            {discountStale && (
              <p className="mt-2 text-xs leading-6 text-amber-600 dark:text-amber-300">
                سبد خرید تغییر کرد، پس کد تخفیف دیگر اعمال نمی‌شود. برای مبلغ جدید دوباره «اعمال» را بزنید.
              </p>
            )}
            {codeError && <p className="mt-2 text-xs text-rose-500">{codeError}</p>}
          </div>

          <div className="space-y-2 border-t border-[var(--hl-border)] pt-3 text-sm">
            <div className="flex items-center justify-between text-[var(--hl-ink-2)]">
              <span>مبلغ کل</span>
              <span className="text-[var(--hl-ink)]">{formatToman(total)}</span>
            </div>
            {activeDiscount && (
              <div className="flex items-center justify-between text-emerald-500">
                <span>تخفیف</span>
                <span>− {formatToman(activeDiscount.amount)}</span>
              </div>
            )}
            {vat > 0 && (
              <div className="flex items-center justify-between text-[var(--hl-ink-2)]">
                <span>مالیات بر ارزش افزوده ({toFa(vatPercent)}٪)</span>
                <span className="text-[var(--hl-ink)]">+ {formatToman(vat)}</span>
              </div>
            )}
            {walletUse > 0 && (
              <div className="flex items-center justify-between text-emerald-500">
                <span>پرداخت از کیف پول</span>
                <span>− {formatToman(walletUse)}</span>
              </div>
            )}
            {fee > 0 && (
              <div className="flex items-center justify-between text-amber-600/90">
                <span>کارمزد/مالیات درگاه</span>
                <span>+ {formatToman(fee)}</span>
              </div>
            )}
            <div className="flex items-center justify-between border-t border-[var(--hl-border)] pt-2">
              <span className="font-bold text-[var(--hl-ink-2)]">مبلغ قابل پرداخت</span>
              <span className="text-lg font-bold text-emerald-500">{formatToman(finalPayable)}</span>
            </div>
          </div>
          {!emailVerified && (
            <div className="mt-4 rounded-xl border border-amber-500/30 bg-amber-500/[0.08] p-4 text-sm">
              <p className="font-bold text-amber-600">تأیید ایمیل لازم است</p>
              <p className="mt-1 leading-7 text-amber-700">برای ثبت سفارش ابتدا ایمیل خود را تأیید کنید. لینک تأیید به ایمیل شما ارسال شده است.</p>
              {resent ? (
                <p className="mt-2 text-emerald-500">ایمیل تأیید دوباره ارسال شد.</p>
              ) : (
                <>
                  <button onClick={resendVerification} disabled={resending} className="mt-2 rounded-lg border border-amber-500/40 px-3 py-1.5 text-xs font-bold text-amber-600 transition hover:bg-amber-500/10 disabled:opacity-60">
                    {resending ? "در حال ارسال..." : "ارسال مجدد ایمیل تأیید"}
                  </button>
                  {resendError && <p className="mt-2 text-xs leading-6 text-rose-500">{resendError}</p>}
                </>
              )}
            </div>
          )}
          {rulesRequired && overLevelItems.length === 0 && (
            <label className="mt-4 flex cursor-pointer items-start gap-2.5 rounded-xl border border-[var(--hl-border)] bg-[var(--hl-border)]/20 p-3.5 text-sm text-[var(--hl-ink-2)]">
              <input
                type="checkbox"
                checked={rulesAccepted}
                onChange={(e) => setRulesAccepted(e.target.checked)}
                className="mt-0.5 h-4 w-4 shrink-0 accent-[#ef233c]"
              />
              <span className="leading-6">تمام قوانین مربوط به محصولات سبد خریدم را خوانده‌ام و می‌پذیرم.</span>
            </label>
          )}
          {priceNotice && (
            <p className="mt-3 rounded-lg border border-amber-500/25 bg-amber-500/[0.07] px-3 py-2 text-xs leading-6 text-amber-600 dark:text-amber-300">
              {priceNotice}
            </p>
          )}
          {error && <p className="mt-3 text-sm text-rose-500">{error}</p>}
          <button
            onClick={placeOrder}
            disabled={placing || items.length === 0 || !emailVerified || overLevelItems.length > 0 || infoIncomplete || rulesIncomplete || (needsMethod && (methodId === null || (viaGateway ? pay.cardId === null : !isCardToCardComplete(pay))))}
            className="mt-5 flex h-12 w-full items-center justify-center rounded-xl bg-gradient-to-l from-[#ff7a2e] to-[#f0392c] text-sm font-bold text-white transition hover:brightness-110 disabled:opacity-60"
          >
            {placing ? (handover || "در حال ثبت...") : viaGateway ? "ورود به درگاه پرداخت" : "پرداخت و ثبت سفارش"}
          </button>
        </div>
      </div>

      {handover && (
        <div className="fixed inset-0 z-[60] grid place-items-center bg-black/75 p-4 backdrop-blur-sm">
          <div className="flex flex-col items-center gap-4 rounded-2xl border border-[var(--hl-border)] hl-card px-8 py-7 text-center shadow-2xl">
            <span className="h-10 w-10 animate-spin rounded-full border-2 border-[#ff7a2e] border-t-transparent" />
            <p className="text-sm font-bold text-[var(--hl-ink)]">{handover}</p>
            <p className="max-w-xs text-xs leading-6 text-[var(--hl-ink-2)]">
              این صفحه را نبندید. تا لحظاتی دیگر به درگاه پرداخت منتقل می‌شوید.
            </p>
          </div>
        </div>
      )}

      {levelModal && (
        <div className="fixed inset-0 z-50 grid place-items-center p-4">
          <div onClick={() => setLevelModal(false)} className="absolute inset-0 bg-black/70 backdrop-blur-sm" />
          <div className="relative w-full max-w-md rounded-2xl border border-[var(--hl-border)] hl-card p-6 shadow-2xl">
            <div className="mx-auto mb-4 grid h-12 w-12 place-items-center rounded-full bg-amber-500/15 text-2xl text-amber-600">!</div>
            <h3 className="text-center text-lg font-bold text-[var(--hl-ink)]">نیاز به ارتقای سطح حساب</h3>
            <p className="mt-2 text-center text-sm leading-7 text-[var(--hl-ink-2)]">
              این محصول(ها) برای سطح فعلی حساب شما در دسترس نیستند. می‌توانید آن‌ها را از سبد حذف کنید یا سطح حساب خود را ارتقا دهید:
            </p>
            <ul className="mt-4 space-y-2">
              {overLevelItems.map((i) => (
                <li key={`${i.productId}:${i.planId ?? ""}:${i.renewToken ?? ""}`} className="flex items-center justify-between gap-3 rounded-xl border border-[var(--hl-border)] bg-[var(--hl-border)]/20 px-4 py-2.5">
                  <div className="flex min-w-0 items-center gap-3">
                    <img loading="lazy" decoding="async" src={i.image || undefined} alt={i.name} className="h-9 w-9 rounded-lg object-cover" />
                    <span className="truncate text-sm text-[var(--hl-ink-2)]">{i.name}</span>
                  </div>
                  <button
                    onClick={() => removeFromCart(i.productId, i.planId ?? null, i.renewToken ?? null)}
                    className="shrink-0 rounded-lg border border-rose-500/40 px-3 py-1.5 text-xs font-bold text-rose-500 transition hover:bg-rose-500/10"
                  >
                    حذف از سبد
                  </button>
                </li>
              ))}
            </ul>
            <div className="mt-6 flex gap-3">
              <Link href="/account/kyc" className="grid h-11 flex-1 place-items-center rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] text-sm font-bold text-white transition hover:brightness-110">
                ارتقای سطح حساب
              </Link>
              <button onClick={() => setLevelModal(false)} className="h-11 rounded-xl border border-[var(--hl-border)] px-6 text-sm font-bold text-[var(--hl-ink-2)] transition hover:bg-[var(--hl-border)]/40">
                بستن
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
