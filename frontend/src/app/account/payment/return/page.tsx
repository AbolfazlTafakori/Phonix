"use client";

import { Suspense, useEffect, useState } from "react";
import Link from "next/link";
import { useSearchParams } from "next/navigation";
import { api } from "@/lib/api";
import type { ResidPaymentStatus } from "@/lib/types";

// Where the gateway sends the buyer back to. What the gateway puts in the address is only a hint — the
// real answer comes from asking our own server, which asks the gateway itself. So this page never decides
// anything from the query string; it polls until the payment is settled or the buyer gives up.
export default function PaymentReturnPage() {
  return (
    <Suspense fallback={null}>
      <Return />
    </Suspense>
  );
}

function Return() {
  const code = useSearchParams().get("order_ref") ?? "";
  const [state, setState] = useState<ResidPaymentStatus | null>(null);
  const [tries, setTries] = useState(0);
  const [failed, setFailed] = useState(false);

  useEffect(() => {
    if (!code) return;
    let alive = true;
    const ask = async () => {
      try {
        const s = await api.resid.statusByCode(code);
        if (!alive) return;
        setState(s);
        if (s.txStatus === "Pending") setTimeout(() => alive && setTries((t) => t + 1), 3000);
      } catch {
        if (alive) setFailed(true);
      }
    };
    ask();
    return () => {
      alive = false;
    };
  }, [code, tries]);

  const approved = state?.txStatus === "Approved";
  const rejected = state?.txStatus === "Rejected";
  // Twelve tries is about thirty-five seconds. A bank message can take longer than that, and the sweep on
  // the server keeps watching either way — so this stops nagging and tells them where to look instead.
  const stillWaiting = !approved && !rejected && tries >= 12;

  return (
    <div className="mx-auto max-w-[640px] px-5 py-20 text-center">
      <div
        className="mx-auto mb-4 grid h-16 w-16 place-items-center rounded-full text-3xl"
        style={
          approved
            ? { background: "rgba(16,185,129,0.15)", color: "#10b981" }
            : rejected
              ? { background: "rgba(244,63,94,0.15)", color: "#f43f5e" }
              : { background: "rgba(230,0,83,0.12)", color: "#e60053" }
        }
      >
        {approved ? "✓" : rejected ? "✕" : "…"}
      </div>

      <h1 className="text-2xl font-bold" style={{ color: "var(--ac-title)" }}>
        {approved ? "پرداخت شما تأیید شد" : rejected ? "این پرداخت رد شد" : "در حال بررسی پرداخت"}
      </h1>

      <p className="mt-3 text-sm leading-7" style={{ color: "var(--ac-muted)" }}>
        {failed || !code
          ? "وضعیت این پرداخت را از بخش سفارش‌ها یا کیف پول خود دنبال کنید."
          : approved
            ? "مبلغ دریافت شد و سفارش شما به مرحله‌ی بعد رفت."
            : rejected
              ? "اگر مبلغ از حساب شما کسر شده، با پشتیبانی تماس بگیرید."
              : stillWaiting
                ? "گاهی رسیدن پیامک بانک چند دقیقه طول می‌کشد. این صفحه را می‌توانید ببندید؛ به‌محض تأیید، در سفارش‌ها و کیف پول شما ثبت می‌شود."
                : "پرداخت شما به بانک رسیده و در حال تأیید است؛ چند لحظه صبر کنید."}
      </p>

      <div className="mt-6 flex flex-wrap items-center justify-center gap-3">
        <Link href="/account/orders" className="rounded-xl bg-gradient-to-l from-[#ff7a2e] to-[#f0392c] px-8 py-3 text-sm font-bold text-white transition hover:brightness-110">
          سفارش‌های من
        </Link>
        <Link href="/account/wallet" className="rounded-xl border px-8 py-3 text-sm font-bold transition" style={{ borderColor: "var(--ac-panel-border)", color: "var(--ac-text)" }}>
          کیف پول
        </Link>
      </div>
    </div>
  );
}
