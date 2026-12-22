"use client";

import { useEffect, useRef, useState } from "react";
import { api } from "@/lib/api";
import type { SeatSubmission } from "@/lib/types";

// The information a customer files for ONE seat of a shared account: a picture and a note. Some services can't
// be set up without something from the buyer, and on a multi-seat purchase every person on the account needs to
// send their OWN details — so this form is scoped to the seat currently selected above it, and each seat keeps
// its own picture, text and review state.
//
// Editable until staff review the seat; after that it renders read-only with the reviewer's note (if any), so a
// customer can still see what they sent but can't change what's already being worked on. A REJECTED seat is the
// opposite: staff cleared what was sent, so the form comes back empty and open, with the reason above it.

const MAX_TEXT = 2000;

// The guide notice is the same for every seat on the page, so it is fetched once per session and shared
// rather than re-requested by each form that mounts.
type Guide = { text: string; linkText: string; url: string };
let guideCache: Guide | null = null;
let guideRequest: Promise<Guide | null> | null = null;

function loadGuide(): Promise<Guide | null> {
  if (guideCache) return Promise.resolve(guideCache);
  guideRequest ??= api.siteContent
    .get()
    .then((c) => {
      guideCache = c.seatInfoGuide ?? null;
      return guideCache;
    })
    // The form is useful without it; a failed fetch just means no notice this time.
    .catch(() => null);
  return guideRequest;
}

export default function SeatInfoForm({
  orderId,
  unitId,
  seatIndex,
  seatLabel,
  hint,
  submission,
  onSaved,
}: {
  orderId: number;
  unitId: number;
  seatIndex: number;
  seatLabel: string;
  // The plan's own wording for what to send; blank falls back to a generic instruction.
  hint?: string;
  submission?: SeatSubmission;
  onSaved: (s: SeatSubmission) => void;
}) {
  const [text, setText] = useState(submission?.text ?? "");
  // The picture chosen but not yet sent: previewed locally so the customer sees it before saving.
  const [pending, setPending] = useState<{ file: File; preview: string } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");
  const [saved, setSaved] = useState(false);
  const [guide, setGuide] = useState<Guide | null>(guideCache);
  const fileRef = useRef<HTMLInputElement>(null);

  // Filed details are frozen: only staff can unlock them (reopen or reject). `editable` is the server's verdict.
  const locked = submission ? !submission.editable : false;
  const rejected = submission?.status === "Rejected";
  // Staff handed it back: the form opens with what was sent, and saving keeps that on record.
  const reopened = submission?.status === "Pending" && submission.editable;
  const history = submission?.history ?? [];
  // A seat with nothing sent yet, or with changes the customer hasn't saved.
  const dirty = !submission || text !== submission.text || pending !== null;

  useEffect(() => {
    let alive = true;
    loadGuide().then((g) => { if (alive) setGuide(g); });
    return () => { alive = false; };
  }, []);

  function pick(file: File | undefined) {
    setError("");
    if (!file) return;
    if (!file.type.startsWith("image/")) return setError("فقط فایل تصویری قابل ارسال است.");
    // No size check here: the upload shrinks the photo first (api.seatInfo.upload), so a large camera photo
    // goes through, and anything still too big is refused by the server with its own message.
    setPending({ file, preview: URL.createObjectURL(file) });
  }

  async function save() {
    setBusy(true);
    setError("");
    try {
      // Upload first: the submission stores only the returned id, never the bytes.
      const imageId = pending ? await api.seatInfo.upload(pending.file) : null;
      const result = await api.seatInfo.save({ orderId, unitId, seatIndex, seatLabel, imageId, text: text.trim() });
      onSaved(result);
      setPending(null);
      setSaved(true);
      setTimeout(() => setSaved(false), 2500);
    } catch (e) {
      setError(e instanceof Error ? e.message : "خطا در ذخیره‌ی اطلاعات");
    } finally {
      setBusy(false);
    }
  }

  // Whatever is sent now is final until staff unlock it again, so the footer says so before every send.
  const statusNote = "پس از ارسال، امکان ویرایش ندارید؛ اطلاعات را با دقت وارد کنید.";

  // What to show in the image slot: a freshly picked file wins, otherwise whatever is already on file.
  const imageSrc = pending?.preview ?? (submission?.imageId ? api.seatInfo.imageSrc(submission.imageId) : null);

  return (
    <div className="space-y-3 rounded-xl p-3" style={{ background: "var(--ac-panel-bg)", border: "1px solid var(--ac-panel-border)" }}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="text-sm font-bold" style={{ color: "var(--ac-title)" }}>
          اطلاعات این پروفایل
        </span>
        <span className="flex items-center gap-2 text-[11px]">
          <span dir="ltr" className="rounded px-1.5 py-0.5 font-bold" style={{ background: "var(--ac-menu-hover)", color: "var(--ac-muted)", unicodeBidi: "isolate" }}>
            {seatLabel}
          </span>
          {submission && (
            <span
              className="rounded px-1.5 py-0.5 font-bold"
              style={
                rejected
                  ? { background: "rgba(225,29,72,0.14)", color: "#be123c" }
                  : submission.status === "Reviewed"
                    ? { background: "rgba(16,185,129,0.14)", color: "#059669" }
                    : { background: "rgba(245,158,11,0.14)", color: "#b45309" }
              }
            >
              {rejected ? "رد شد" : submission.status === "Reviewed" ? "بررسی شد" : reopened ? "باز برای ویرایش" : "در انتظار بررسی"}
            </span>
          )}
        </span>
      </div>

      {/* The one thing a buyer must read before filling this in. Deliberately the loudest element in the
          box, and the article is a link in its own right — underlined, with the words saying what it is —
          so nobody reads "طبق مقاله‌ی زیر" and then looks for a link that isn't obviously there. */}
      {guide?.url?.trim() && (
        <div
          className="rounded-xl p-3.5"
          style={{ background: "rgba(230,0,83,0.08)", border: "1px solid rgba(230,0,83,0.35)" }}
        >
          <p className="text-[15px] font-black leading-7" style={{ color: "var(--ac-title)" }}>
            {guide.text?.trim() || "مشخصات دستگاه خود را طبق مقاله‌ی زیر ثبت کنید"}
          </p>
          <a
            href={guide.url.trim()}
            target="_blank"
            rel="noopener noreferrer"
            className="mt-2 inline-flex items-center gap-1.5 text-sm font-black underline decoration-2 underline-offset-4 transition hover:brightness-110"
            style={{ color: "#e60053" }}
          >
            <svg viewBox="0 0 24 24" aria-hidden="true" className="h-4 w-4" fill="none" stroke="currentColor" strokeWidth="2.2" strokeLinecap="round" strokeLinejoin="round">
              <path d="M14 4h6v6" /><path d="M20 4 11 13" /><path d="M18 14v5a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V7a1 1 0 0 1 1-1h5" />
            </svg>
            {guide.linkText?.trim() || "مقاله‌ی راهنمای ثبت مشخصات دستگاه"}
          </a>
        </div>
      )}

      <p className="whitespace-pre-wrap text-[11px] leading-5" style={{ color: "var(--ac-muted)" }}>
        {hint?.trim()
          ? hint.trim()
          : "برای راه‌اندازی این پروفایل به اطلاعات شما نیاز داریم. تصویر و توضیح مربوط به همین پروفایل را وارد کنید؛ اگر اشتراک شما چند کاربره است، برای هر پروفایل جداگانه این کار را انجام دهید."}
      </p>

      {/* image slot — a tap opens the picker; the current or freshly chosen picture previews in place */}
      <div className="space-y-2">
        <span className="text-[11px] font-bold" style={{ color: "var(--ac-muted)" }}>تصویر</span>
        <input
          ref={fileRef}
          type="file"
          accept="image/*"
          className="hidden"
          onChange={(e) => pick(e.target.files?.[0])}
        />
        {imageSrc ? (
          <div className="space-y-2">
            {/* eslint-disable-next-line @next/next/no-img-element */}
            <img
              src={imageSrc}
              alt={`تصویر پروفایل ${seatLabel}`}
              className="max-h-56 w-full rounded-lg object-contain"
              style={{ background: "var(--ac-menu-hover)", border: "1px solid var(--ac-panel-border)" }}
            />
            {!locked && (
              <button
                type="button"
                onClick={() => fileRef.current?.click()}
                className="rounded-lg px-3 py-1.5 text-xs font-bold transition hover:brightness-105"
                style={{ background: "var(--ac-menu-hover)", border: "1px solid var(--ac-panel-border)", color: "var(--ac-text)" }}
              >
                تغییر تصویر
              </button>
            )}
          </div>
        ) : locked ? (
          <p className="text-xs" style={{ color: "var(--ac-muted)" }}>تصویری ارسال نشده است.</p>
        ) : (
          <button
            type="button"
            onClick={() => fileRef.current?.click()}
            className="flex w-full flex-col items-center gap-1 rounded-lg px-3 py-6 text-xs font-bold transition hover:brightness-105"
            style={{ background: "var(--ac-menu-hover)", border: "1px dashed var(--ac-panel-border)", color: "var(--ac-muted)" }}
          >
            <span className="text-lg" aria-hidden>＋</span>
            انتخاب تصویر
          </button>
        )}
      </div>

      {/* note */}
      <div className="space-y-2">
        <span className="text-[11px] font-bold" style={{ color: "var(--ac-muted)" }}>توضیحات</span>
        {locked ? (
          <p className="whitespace-pre-wrap rounded-lg px-3 py-2 text-sm" style={{ background: "var(--ac-menu-hover)", border: "1px solid var(--ac-panel-border)", color: "var(--ac-text)" }}>
            {submission?.text || "—"}
          </p>
        ) : (
          <textarea
            value={text}
            onChange={(e) => setText(e.target.value.slice(0, MAX_TEXT))}
            rows={3}
            placeholder="اطلاعات لازم برای این پروفایل را بنویسید…"
            className="w-full resize-y rounded-lg px-3 py-2 text-sm outline-none"
            style={{ background: "var(--ac-menu-hover)", border: "1px solid var(--ac-panel-border)", color: "var(--ac-text)" }}
          />
        )}
      </div>

      {/* A rejection has to explain itself: the customer arrives to find the form empty, and without this
          they would read that as their upload having been lost. With no reason on file, say what to do. */}
      {rejected ? (
        <p className="rounded-lg px-3 py-2 text-xs leading-5" style={{ background: "rgba(225,29,72,0.10)", border: "1px solid rgba(225,29,72,0.28)", color: "var(--ac-text)" }}>
          <b>اطلاعات قبلی تأیید نشد؛ اطلاعات جدید را وارد کنید.</b>{" "}
          {submission?.reviewNote
            ? `دلیل: ${submission.reviewNote}`
            : "دلیلی ثبت نشده است؛ لطفاً اطلاعات را دوباره وارد کنید."}
        </p>
      ) : (
        submission?.reviewNote && (
          <p className="rounded-lg px-3 py-2 text-xs leading-5" style={{ background: "rgba(59,130,246,0.10)", border: "1px solid rgba(59,130,246,0.28)", color: "var(--ac-text)" }}>
            <b>پیام پشتیبانی:</b> {submission.reviewNote}
          </p>
        )
      )}

      {reopened && (
        <p className="rounded-lg px-3 py-2 text-xs leading-5" style={{ background: "rgba(245,158,11,0.10)", border: "1px solid rgba(245,158,11,0.28)", color: "var(--ac-text)" }}>
          این اطلاعات برای ویرایش باز شده است. اطلاعات فعلی را اصلاح کنید یا مشخصات دستگاه جدید را وارد و ارسال کنید؛
          اطلاعات قبلی شما پاک نمی‌شود و در سوابق باقی می‌ماند.
        </p>
      )}

      {error && <p className="text-xs font-bold" style={{ color: "#dc2626" }}>{error}</p>}

      {locked ? (
        <p className="text-[11px]" style={{ color: "var(--ac-muted)" }}>
          این اطلاعات ثبت شده و قابل ویرایش نیست. برای تغییر، با پشتیبانی تماس بگیرید تا آن را برای ویرایش باز کند.
        </p>
      ) : (
        <div className="flex flex-wrap items-center justify-between gap-2">
          <span className="text-[11px]" style={{ color: "var(--ac-muted)" }}>
            {saved ? "ذخیره شد ✓" : statusNote}
          </span>
          <button
            type="button"
            onClick={save}
            disabled={busy || !dirty || (text.trim() === "" && !pending && !submission?.imageId)}
            className="rounded-lg px-4 py-2 text-sm font-bold text-white transition hover:brightness-110 disabled:opacity-50"
            style={{ background: "linear-gradient(to left, #1733d6, #3a64f2)" }}
          >
            {busy ? "در حال ارسال…" : rejected ? "ارسال دوباره" : submission ? "ثبت تغییرات" : "ارسال"}
          </button>
        </div>
      )}

      {history.length > 0 && (
        <details className="rounded-lg px-3 py-2" style={{ background: "var(--ac-menu-hover)", border: "1px solid var(--ac-panel-border)" }}>
          <summary className="cursor-pointer text-[11px] font-bold" style={{ color: "var(--ac-muted)" }}>
            اطلاعات قبلی ثبت‌شده ({history.length.toLocaleString("fa-IR")})
          </summary>
          <div className="mt-2 space-y-3">
            {history.map((v, i) => (
              <div key={i} className="flex gap-3 border-t pt-3 first:border-t-0 first:pt-0" style={{ borderColor: "var(--ac-divider)" }}>
                {v.imageId && (
                  <img
                    src={api.seatInfo.imageSrc(v.imageId)}
                    alt={`تصویر قبلی ${v.seatLabel}`}
                    className="h-16 w-16 shrink-0 rounded-md object-cover"
                    style={{ border: "1px solid var(--ac-panel-border)" }}
                  />
                )}
                <div className="min-w-0 space-y-1">
                  <p className="text-[11px]" style={{ color: "var(--ac-muted)" }}>
                    {new Date(v.submittedAtUtc).toLocaleDateString("fa-IR")}
                  </p>
                  <p className="whitespace-pre-wrap text-xs" style={{ color: "var(--ac-text)" }}>{v.text || "—"}</p>
                </div>
              </div>
            ))}
          </div>
        </details>
      )}
    </div>
  );
}
