"use client";

import { useEffect, useState } from "react";
import Link from "next/link";
import { api } from "@/lib/api";
import { useAuth } from "@/lib/auth";
import { formatToman, toFa } from "@/lib/format";
import { orderStatusLabel } from "@/lib/labels";
import { PageTitle, Panel } from "@/components/account/Panel";
import DeliveryContent from "@/components/account/DeliveryContent";
import SeatDelivery, { RevokedNote, parseSeats } from "@/components/account/SeatDelivery";
import PanelDelivery from "@/components/account/PanelDelivery";
import ProductTutorials from "@/components/account/ProductTutorials";
import { StatusBadge } from "@/components/admin/ui";
import type { Order, SeatRevocation, Tutorial } from "@/lib/types";

const cancellable = (status: Order["status"]) => status === "PendingApproval" || status === "Preparing";

// What is left of the gateway's hold on this payment, said plainly. Once it is gone the order is released
// on its own a few minutes later, so the buyer is told that rather than left wondering.
function payWindow(expiresAtUtc: string): string {
  const left = Math.round((new Date(expiresAtUtc).getTime() - Date.now()) / 60000);
  if (left > 1) return `${left.toLocaleString("fa-IR")} دقیقه تا پایان مهلت پرداخت`;
  if (left >= 0) return "کمتر از یک دقیقه تا پایان مهلت پرداخت";
  return "مهلت پرداخت گذشت — این سفارش به‌زودی لغو می‌شود";
}

export default function OrdersPage() {
  const { user } = useAuth();
  const [orders, setOrders] = useState<Order[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [penalty, setPenalty] = useState(0);
  const [cancelling, setCancelling] = useState<number | null>(null);
  const [confirmOrder, setConfirmOrder] = useState<Order | null>(null);
  // per-order selected product logo: orderId → productId whose delivery info is shown (null = none open).
  const [selected, setSelected] = useState<Record<number, number | null>>({});
  // productId → «لوگو سرویس» from the catalog; order items only carry the product image, so the square
  // service logo set in the admin panel is resolved live (falls back to the item image when unset).
  const [logoMap, setLogoMap] = useState<Record<number, string>>({});
  // Seats of these orders that are out of warranty. Loaded up front because it changes how the ORDER LIST
  // looks — a service with a closed seat is greyed out before anything is opened — and the reason replaces the
  // account details once it is.
  const [revocations, setRevocations] = useState<SeatRevocation[]>([]);
  // Orders whose unpaid remainder is sitting on the automatic gateway, so the buyer can go back and finish
  // paying instead of being stranded with an order they cannot pay for.
  // order code → when its reserved amount at the gateway runs out (null when it has none open yet).
  const [gatewayOrders, setGatewayOrders] = useState<Map<string, string | null>>(new Map());
  const [resuming, setResuming] = useState<string | null>(null);
  const [handover, setHandover] = useState("");
  // How-to guides for the products this customer has paid for (the server only returns those).
  const [tutorials, setTutorials] = useState<Tutorial[]>([]);
  const tutorialsFor = (productId: number) => tutorials.filter((t) => t.productIds.includes(productId));

  // Back to the gateway for an order whose payment was never finished. The server hands back the link that
  // is already open when there is one, so this never reserves a second amount for the same order.
  async function resumePayment(code: string) {
    setResuming(code);
    setHandover("در حال اتصال به درگاه پرداخت...");
    try {
      const link = await api.resid.startForOrder(code);
      setHandover("در حال انتقال به صفحه‌ی پرداخت...");
      window.location.href = link.url;
    } catch (e) {
      setHandover("");
      setError(e instanceof Error ? e.message : "ورود به درگاه ممکن نشد. کمی بعد دوباره تلاش کنید.");
      setResuming(null);
    }
  }

  useEffect(() => {
    if (!user) return;
    (async () => {
      try {
        const [list] = await Promise.all([
          api.orders.forUser(user.id),
          api.pricing.getSettings().then((s) => setPenalty(s.cancellationPenaltyPercent)).catch(() => {}),
          api.products
            .list()
            .then((prods) => setLogoMap(Object.fromEntries(prods.filter((p) => p.logo).map((p) => [p.id, p.logo]))))
            .catch(() => {}),
          // A failure here only hides the guides; the orders themselves still load.
          api.tutorials.mine().then(setTutorials).catch(() => {}),
          // Same here: without it nothing is marked closed, but the orders page still works.
          api.seatInfo.myRevocations().then(setRevocations).catch(() => {}),
          // And here: without it the «ادامه‌ی پرداخت» button simply does not appear.
          api.account
            .transactions()
            .then((txs) =>
              setGatewayOrders(
                new Map(
                  txs
                    .filter((t) => t.status === "Pending" && t.gatewayProvider && t.orderCode)
                    .map((t) => [t.orderCode as string, t.gatewayExpiresAtUtc ?? null]),
                ),
              ),
            )
            .catch(() => {}),
        ]);
        setOrders(list);
        setError("");
      } catch (e) {
        setError(e instanceof Error ? e.message : "خطا در بارگذاری سفارش‌ها. لطفاً بعداً دوباره تلاش کنید.");
      } finally {
        setLoading(false);
      }
    })();
  }, [user]);

  async function doCancel() {
    if (!confirmOrder) return;
    const id = confirmOrder.id;
    setCancelling(id);
    try {
      const updated = await api.orders.cancel(id);
      setOrders((prev) => prev.map((x) => (x.id === id ? updated : x)));
      setConfirmOrder(null);
    } catch (e) {
      alert(e instanceof Error ? e.message : "خطا در لغو سفارش");
    } finally {
      setCancelling(null);
    }
  }

  const collected = confirmOrder ? (confirmOrder.status === "Preparing" ? confirmOrder.total : confirmOrder.walletPaid) : 0;
  const penaltyAmount = Math.round((collected * penalty) / 100);
  const refundAmount = collected - penaltyAmount;

  return (
    <div>
      {/* Over everything while the buyer is on their way to the gateway, so nothing invites a second click. */}
      {handover && (
        <div className="fixed inset-0 z-[60] grid place-items-center bg-black/75 p-4 backdrop-blur-sm">
          <div className="flex flex-col items-center gap-4 rounded-2xl border px-8 py-7 text-center shadow-2xl"
               style={{ background: "var(--ac-panel)", borderColor: "var(--ac-panel-border)" }}>
            <span className="h-10 w-10 animate-spin rounded-full border-2 border-t-transparent" style={{ borderColor: "var(--ac-btn)", borderTopColor: "transparent" }} />
            <p className="text-sm font-bold" style={{ color: "var(--ac-title)" }}>{handover}</p>
            <p className="max-w-xs text-xs leading-6" style={{ color: "var(--ac-muted)" }}>
              این صفحه را نبندید. تا لحظاتی دیگر به درگاه پرداخت منتقل می‌شوید.
            </p>
          </div>
        </div>
      )}
      <PageTitle title="سفارش‌های من" desc="وضعیت سفارش‌ها و تاریخچه‌ی خرید شما." />

      {loading ? (
        <Panel>
          <div className="grid h-24 place-items-center">
            <span className="inline-block h-7 w-7 animate-spin rounded-full border-2 border-[rgba(166,102,45,0.2)] border-t-[#FF5A1F]" />
          </div>
        </Panel>
      ) : error ? (
        <Panel>
          <div className="py-8 text-center">
            <p className="text-rose-600">{error}</p>
            <button onClick={() => location.reload()} className="mt-4 inline-block rounded-xl border border-[color:var(--ac-panel-border)] px-6 py-2.5 text-sm font-bold transition hover:bg-[color:var(--ac-menu-hover)]" style={{ color: "var(--ac-text)" }}>
              تلاش مجدد
            </button>
          </div>
        </Panel>
      ) : orders.length === 0 ? (
        <Panel>
          <div className="py-8 text-center">
            <p style={{ color: "var(--ac-muted)" }}>هنوز سفارشی ثبت نکرده‌اید.</p>
            <Link href="/products" className="mt-4 inline-block rounded-xl px-6 py-2.5 text-sm font-bold text-white transition hover:brightness-110" style={{ background: "var(--ac-btn)" }}>
              شروع خرید
            </Link>
          </div>
        </Panel>
      ) : (
        <div className="space-y-4">
          {orders.map((o) => (
            <Panel key={o.id}>
              <div className="flex flex-wrap items-center justify-between gap-3 border-b pb-3" style={{ borderColor: "var(--ac-divider)" }}>
                <div>
                  <p className="font-mono text-sm" style={{ color: "var(--ac-text)" }}>{o.code}</p>
                  <p className="text-xs" style={{ color: "var(--ac-muted)" }}>{o.date} · {o.paymentMethod}</p>
                </div>
                <StatusBadge status={orderStatusLabel[o.status]} />
              </div>

              <div className="mt-3 space-y-2">
                {o.items.map((it) => (
                  <div key={`${it.productId}:${it.plan ?? ""}`} className="flex items-center gap-3">
                    <img loading="lazy" decoding="async" src={it.image || undefined} alt={it.name} className="h-10 w-10 rounded-lg object-cover" />
                    <span className="flex-1 text-sm" style={{ color: "var(--ac-text)" }}>
                      {it.name} × {it.quantity}
                      {it.plan && <span style={{ color: "var(--ac-muted)" }}> · {it.plan}</span>}
                    </span>
                    <span className="text-sm" style={{ color: "var(--ac-muted)" }}>{formatToman(it.lineTotal)}</span>
                  </div>
                ))}
              </div>

              <div className="mt-3 flex items-center justify-between border-t pt-3" style={{ borderColor: "var(--ac-divider)" }}>
                <span className="text-sm" style={{ color: "var(--ac-muted)" }}>مبلغ کل</span>
                <span className="font-bold text-emerald-600">{formatToman(o.total)}</span>
              </div>

              {(() => {
                const units = o.units ?? [];
                // one logo per distinct product line; legacy orders (no units) get a single pseudo-product
                // from the first item so the order-level deliveryContent stays reachable.
                const products = o.items
                  .map((it) => ({ productId: it.productId, name: it.name, image: logoMap[it.productId] || it.image }))
                  .filter((p, i, arr) => arr.findIndex((x) => x.productId === p.productId) === i);
                const legacy = units.length === 0;
                const unitsOf = (pid: number) => units.filter((u) => u.productId === pid);
                // Seats of THIS order that are closed, and the ones belonging to one account.
                const closed = revocations.filter((r) => r.orderId === o.id);
                const closedOf = (unitId: number) => closed.filter((r) => r.unitId === unitId);
                // A service is shown as out of warranty as soon as ANY of its seats is closed — the buyer
                // should see at a glance that something is wrong with it, then find which profile inside.
                const closedProduct = (pid: number) =>
                  closed.some((r) => unitsOf(pid).some((u) => u.id === r.unitId));
                const deliveredOf = (pid: number) =>
                  legacy
                    ? o.deliveryContent?.trim()
                      ? 1
                      : 0
                    : unitsOf(pid).filter((u) => u.delivered && u.deliveryContent.trim()).length;
                const totalOf = (pid: number) => (legacy ? 1 : unitsOf(pid).length);
                const sel = selected[o.id] ?? null;
                const toggle = (pid: number) =>
                  setSelected((s) => ({ ...s, [o.id]: s[o.id] === pid ? null : pid }));

                const selProduct = sel === null ? null : products.find((p) => p.productId === sel) ?? null;
                // A closed one-user account comes back with its content withheld, so it is kept in the list by
                // its revocation — otherwise it would read as "not delivered yet" instead of "out of warranty".
                const selUnits = sel === null
                  ? []
                  : unitsOf(sel).filter((u) => u.delivered && (u.deliveryContent.trim() || closedOf(u.id).length > 0));
                const selMulti = sel === null ? false : totalOf(sel) > 1;

                return (
                  <>
                    <div className="mt-3 flex flex-wrap items-center justify-between gap-3">
                      {/* product logos — start side (right in RTL), aligned with the invoice button */}
                      <div className="flex flex-wrap items-center gap-2">
                        {products.map((p) => {
                          const delivered = deliveredOf(p.productId);
                          const total = totalOf(p.productId);
                          const active = sel === p.productId;
                          const outOfWarranty = closedProduct(p.productId);
                          return (
                            <button
                              key={p.productId}
                              type="button"
                              onClick={() => toggle(p.productId)}
                              title={`${p.name} — ${
                                outOfWarranty
                                  ? "خارج از گارانتی"
                                  : delivered > 0
                                    ? `اطلاعات سرویس (${toFa(delivered)}/${toFa(total)})`
                                    : "در انتظار تحویل"
                              }`}
                              className={`relative rounded-xl transition ${active ? "ring-2 ring-[#FF5A1F]" : "hover:brightness-95"}`}
                            >
                              <img
                                loading="lazy"
                                decoding="async"
                                src={p.image}
                                alt={p.name}
                                className={`h-10 w-10 rounded-xl object-cover ${delivered === 0 || outOfWarranty ? "opacity-50 grayscale" : ""}`}
                              />
                              {delivered > 0 && !outOfWarranty && (
                                <span className="absolute -left-1 -top-1 grid h-4 w-4 place-items-center rounded-full bg-emerald-700 text-[10px] text-white">✓</span>
                              )}
                              {tutorialsFor(p.productId).length > 0 && (
                                <span className="absolute -right-1 -top-1 grid h-4 w-4 place-items-center rounded-full bg-[#3a64f2] text-[9px] font-black text-white" title="آموزش دارد">
                                  ؟
                                </span>
                              )}
                              {total > 1 && (
                                <span className="absolute -bottom-1 -left-1 rounded-full bg-[color:var(--ac-menu-hover)] px-1 text-[10px] font-bold" style={{ color: "var(--ac-text)" }}>
                                  {toFa(delivered)}/{toFa(total)}
                                </span>
                              )}
                            </button>
                          );
                        })}

                        {products.length > 0 && (
                          /* The logos are the only way into the delivery details, so they carry a label.
                             It stays on their line rather than dropping below them (where the arrow would
                             point at nothing): flex-1 makes the sentence wrap within itself when space is
                             tight. The arrow is sized in em so it tracks the label. */
                          <span
                            className="flex flex-1 items-center gap-1.5 font-bold"
                            style={{ color: "var(--ac-text)", fontSize: "clamp(11px, 0.5rem + 0.6vw, 15px)", minWidth: 0 }}
                          >
                            <svg viewBox="0 0 24 24" aria-hidden="true" className="shrink-0" style={{ width: "1.2em", height: "1.2em" }} fill="none" stroke="currentColor" strokeWidth="2.25" strokeLinecap="round" strokeLinejoin="round">
                              <path d="M5 12h13M12 5l7 7-7 7" />
                            </svg>
                            {products.some((p) => tutorialsFor(p.productId).length > 0)
                              ? "برای دیدن اطلاعات سرویس و آموزش استفاده، روی لوگو کلیک کنید"
                              : "برای دیدن اطلاعات سرویس روی لوگو کلیک کنید"}
                          </span>
                        )}
                      </div>

                      <div className="flex flex-wrap items-center justify-end gap-2">
                        {o.status === "PendingApproval" && o.total - o.walletPaid > 0 && (
                          <span className="rounded-xl bg-amber-100 px-4 py-2 text-sm font-bold text-amber-700">
                            در انتظار تأیید پرداخت ({formatToman(o.total - o.walletPaid)})
                          </span>
                        )}
                        {/* The way back to a gateway payment the buyer never finished — the tab was closed,
                            the redirect failed, the link ran out. Without this they would have to place the
                            order again, and the first one would sit there holding stock nobody paid for. */}
                        {o.status === "PendingApproval" && o.total - o.walletPaid > 0 && gatewayOrders.has(o.code) && (
                          <button
                            onClick={() => resumePayment(o.code)}
                            disabled={resuming === o.code}
                            className="rounded-xl bg-gradient-to-l from-[#ff7a2e] to-[#f0392c] px-4 py-2 text-sm font-bold text-white transition hover:brightness-110 disabled:opacity-60"
                          >
                            {resuming === o.code ? "در حال اتصال..." : "ادامه‌ی پرداخت"}
                          </button>
                        )}
                        {/* How long the reserved amount still stands. After it runs out the order is let
                            go on its own, so saying nothing would leave the buyer guessing. */}
                        {o.status === "PendingApproval" && gatewayOrders.get(o.code) && (
                          <span className="text-xs font-medium" style={{ color: "var(--ac-muted)" }}>
                            {payWindow(gatewayOrders.get(o.code) as string)}
                          </span>
                        )}
                        <a
                          href={`/invoice?id=${o.id}`}
                          target="_blank"
                          rel="noopener noreferrer"
                          className="rounded-xl border border-[color:var(--ac-panel-border)] px-4 py-2 text-sm font-bold transition hover:bg-[color:var(--ac-menu-hover)]"
                          style={{ color: "var(--ac-text)" }}
                        >
                          فاکتور
                        </a>
                        {cancellable(o.status) && (
                          <button
                            onClick={() => setConfirmOrder(o)}
                            disabled={cancelling === o.id}
                            className="rounded-xl border border-rose-300 px-4 py-2 text-sm font-bold text-rose-600 transition hover:bg-rose-50 disabled:opacity-60"
                          >
                            {cancelling === o.id ? "در حال لغو..." : "لغو سفارش"}
                          </button>
                        )}
                      </div>
                    </div>

                    {/* delivery info for the selected product only */}
                    {selProduct && (
                      <div className="mt-4 space-y-3">
                        <div className="flex items-center gap-2">
                          <img loading="lazy" decoding="async" src={selProduct.image} alt={selProduct.name} className="h-7 w-7 rounded-lg object-cover" />
                          <span className="text-sm font-bold" style={{ color: "var(--ac-title)" }}>{selProduct.name}</span>
                        </div>
                        {legacy && (o.deliveryContent?.trim() || closedOf(0).length > 0) ? (
                          <div className="rounded-xl p-4" style={{ background: "rgba(16,185,129,0.08)", border: "1px solid rgba(16,185,129,0.28)" }}>
                            <div className="mb-2 flex items-center justify-between gap-2">
                              <span className="flex items-center gap-2">
                                <span className="grid h-6 w-6 place-items-center rounded-full bg-emerald-500/20 text-sm text-emerald-500">✓</span>
                                <span className="text-sm font-bold text-emerald-600">اطلاعات سرویس شما</span>
                              </span>
                              {o.deliveredAt && (
                                <span className="text-xs" style={{ color: "var(--ac-muted)" }}>
                                  تحویل <span dir="ltr" style={{ unicodeBidi: "isolate" }}>{o.deliveredAt}</span>
                                </span>
                              )}
                            </div>
                            {/* An order delivered before purchases were split into accounts: unit 0 is the
                                whole thing, so closing it leaves the buyer the reason and nothing else. */}
                            {(() => {
                              const whole = closedOf(0).find((r) => r.seatIndex === 0);
                              return whole
                                ? <RevokedNote reason={whole.reason} />
                                : <DeliveryContent content={o.deliveryContent ?? ""} />;
                            })()}
                          </div>
                        ) : selUnits.length > 0 ? (
                          selUnits.map((u) => {
                            // Shared-account deliveries render as a seat picker; anything else keeps the raw view.
                            const seats = parseSeats(u.deliveryContent);
                            // Its seats were taken back into the pool (an expired subscription, say): the
                            // credentials are somebody else's now, so the buyer gets the reason in their
                            // place rather than a login that no longer works.
                            const ended = !!u.endedAtUtc;
                            return (
                              <div
                                key={u.id}
                                className="rounded-xl p-4"
                                style={ended
                                  ? { background: "rgba(148,163,184,0.10)", border: "1px solid rgba(148,163,184,0.32)" }
                                  : { background: "rgba(16,185,129,0.08)", border: "1px solid rgba(16,185,129,0.28)" }}
                              >
                                <div className="mb-2 flex items-center justify-between gap-2">
                                  <span className="flex items-center gap-2">
                                    <span className={`grid h-6 w-6 place-items-center rounded-full text-sm ${ended ? "bg-white/15 text-white/70" : "bg-emerald-500/20 text-emerald-500"}`}>
                                      {ended ? "⏳" : "✓"}
                                    </span>
                                    <span className={`text-sm font-bold ${ended ? "text-white/70" : "text-emerald-600"}`}>
                                      {ended ? "این اشتراک به پایان رسیده است" : "اطلاعات سرویس شما"}{selMulti ? ` — اکانت ${toFa(u.unitIndex)}` : ""}
                                    </span>
                                  </span>
                                  {u.deliveredAt && (
                                    <span className="text-xs" style={{ color: "var(--ac-muted)" }}>
                                      تحویل <span dir="ltr" style={{ unicodeBidi: "isolate" }}>{u.deliveredAt}</span>
                                    </span>
                                  )}
                                </div>
                                {(() => {
                                  if (ended)
                                    return (
                                      <div className="rounded-xl p-3" style={{ background: "rgba(148,163,184,0.10)", border: "1px solid rgba(148,163,184,0.3)" }}>
                                        <p className="text-sm font-bold leading-7" style={{ color: "var(--ac-text)" }}>
                                          دلیل: {u.endedReason || "پایان مدت اشتراک"}
                                        </p>
                                        <p className="mt-2 text-xs" style={{ color: "var(--ac-muted)" }}>
                                          اطلاعات این اکانت دیگر معتبر نیست. برای تمدید یا پیگیری از پشتیبانی تیکت ثبت کنید.
                                        </p>
                                      </div>
                                    );
                                  const unitClosed = closedOf(u.id);
                                  if (seats.length > 0)
                                    return (
                                      <SeatDelivery
                                        seats={seats}
                                        deviceInfo={u.customerInputs}
                                        orderId={o.id}
                                        unitId={u.id}
                                        revoked={unitClosed}
                                      />
                                    );
                                  // A delivery with no profiles to pick from is addressed as one seat, so
                                  // closing index 0 closes the whole account: the reason is all there is left.
                                  const whole = unitClosed.find((r) => r.seatIndex === 0);
                                  if (whole) return <RevokedNote reason={whole.reason} />;
                                  return u.v2Ray || u.wireGuard ? (
                                    // A panel-provisioned service is a handful of fields, shown as tiles like
                                    // a seat's credentials rather than as raw lines.
                                    <PanelDelivery content={u.deliveryContent} />
                                  ) : (
                                    <DeliveryContent content={u.deliveryContent} />
                                  );
                                })()}
                                {/* A V2Ray account has a live status page of its own — usage, remaining days
                                    and the connection QR — opened in its own tab so it can be shared. */}
                                {u.v2Ray?.token && (
                                  <a
                                    href={`/config/${u.v2Ray.token}`}
                                    target="_blank"
                                    rel="noopener noreferrer"
                                    className="mt-3 flex h-11 w-full items-center justify-center gap-2 rounded-xl text-[13px] font-black text-white transition hover:brightness-105"
                                    style={{ background: "var(--ac-btn)" }}
                                  >
                                    <svg viewBox="0 0 24 24" className="h-4 w-4" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                                      <path d="M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20z" /><path d="M2 12h20M12 2a15 15 0 0 1 0 20 15 15 0 0 1 0-20z" />
                                    </svg>
                                    مشاهده مشخصات و مصرف سرویس
                                  </a>
                                )}
                                {/* Same for a WireGuard service: its own page at /wg/{token}. */}
                                {u.wireGuard?.token && (
                                  <a
                                    href={`/wg/${u.wireGuard.token}`}
                                    target="_blank"
                                    rel="noopener noreferrer"
                                    className="mt-3 flex h-11 w-full items-center justify-center gap-2 rounded-xl text-[13px] font-black text-white transition hover:brightness-105"
                                    style={{ background: "var(--ac-btn)" }}
                                  >
                                    <svg viewBox="0 0 24 24" className="h-4 w-4" fill="none" stroke="currentColor" strokeWidth="2" strokeLinecap="round" strokeLinejoin="round">
                                      <path d="M12 2a10 10 0 1 0 0 20 10 10 0 0 0 0-20z" /><path d="M2 12h20M12 2a15 15 0 0 1 0 20 15 15 0 0 1 0-20z" />
                                    </svg>
                                    مشاهده کانفیگ و مصرف سرویس
                                  </a>
                                )}
                              </div>
                            );
                          })
                        ) : (
                          <div className="rounded-xl border border-amber-300/60 bg-amber-50 p-4 text-sm text-amber-700">
                            این سرویس هنوز تحویل نشده است؛ پس از آماده‌سازی، اطلاعات آن همین‌جا نمایش داده می‌شود.
                          </div>
                        )}
                        <ProductTutorials key={selProduct.productId} tutorials={tutorialsFor(selProduct.productId)} />
                      </div>
                    )}
                  </>
                );
              })()}
            </Panel>
          ))}
        </div>
      )}

      {confirmOrder && (
        <div className="fixed inset-0 z-50 grid place-items-center p-4">
          <div onClick={() => cancelling === null && setConfirmOrder(null)} className="absolute inset-0 bg-black/50 backdrop-blur-sm" />
          <div className="relative w-full max-w-md rounded-2xl p-6 shadow-2xl" style={{ background: "var(--ac-panel-bg)", border: "1px solid var(--ac-panel-border)" }}>
            <div className="mx-auto mb-4 grid h-12 w-12 place-items-center rounded-full bg-rose-100 text-2xl text-rose-600">!</div>
            <h3 className="text-center text-lg font-bold" style={{ color: "var(--ac-title)" }}>لغو سفارش {confirmOrder.code}</h3>

            {collected > 0 ? (
              <>
                <p className="mt-2 text-center text-sm leading-7" style={{ color: "var(--ac-text)" }}>
                  در صورت لغو این سفارش، جریمه‌ی لغو از مبلغ پرداخت‌شده کسر و باقیمانده به کیف پولتان بازمی‌گردد:
                </p>
                <div className="mt-4 space-y-2 rounded-xl bg-[color:var(--ac-menu-hover)] p-4 text-sm">
                  <div className="flex items-center justify-between">
                    <span style={{ color: "var(--ac-muted)" }}>مبلغ پرداخت‌شده</span>
                    <span style={{ color: "var(--ac-title)" }}>{formatToman(collected)}</span>
                  </div>
                  <div className="flex items-center justify-between">
                    <span style={{ color: "var(--ac-muted)" }}>جریمه‌ی لغو ({toFa(penalty)}٪)</span>
                    <span className="text-rose-600">− {formatToman(penaltyAmount)}</span>
                  </div>
                  <div className="flex items-center justify-between border-t pt-2" style={{ borderColor: "var(--ac-divider)" }}>
                    <span className="font-bold" style={{ color: "var(--ac-title)" }}>بازگشت به کیف پول</span>
                    <span className="font-bold text-emerald-600">{formatToman(refundAmount)}</span>
                  </div>
                </div>
              </>
            ) : (
              <p className="mt-3 text-center text-sm leading-7" style={{ color: "var(--ac-text)" }}>
                هنوز مبلغی برای این سفارش از کیف پول شما کسر نشده است. آیا از لغو آن مطمئن هستید؟
              </p>
            )}

            <div className="mt-6 flex gap-3">
              <button
                onClick={doCancel}
                disabled={cancelling !== null}
                className="h-11 flex-1 rounded-xl text-sm font-bold text-white transition hover:brightness-110 disabled:opacity-60"
                style={{ background: "linear-gradient(135deg, #e60053, #9c0038)" }}
              >
                {cancelling !== null ? "در حال لغو..." : "بله، لغو کن"}
              </button>
              <button
                onClick={() => setConfirmOrder(null)}
                disabled={cancelling !== null}
                className="h-11 flex-1 rounded-xl border border-[color:var(--ac-panel-border)] text-sm font-bold transition hover:bg-[color:var(--ac-menu-hover)] disabled:opacity-60"
                style={{ color: "var(--ac-text)" }}
              >
                انصراف
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
