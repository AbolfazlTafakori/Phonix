"use client";

import { useCallback, useEffect, useMemo, useState } from "react";
import { api } from "@/lib/api";
import type { BroadcastPerson, BroadcastPreview, BroadcastSegment, TicketPriority } from "@/lib/types";
import { Card, PageHeader, Spinner, Field, inputCls } from "@/components/admin/ui";
import { formatNumber } from "@/lib/format";

// One message, written once, to a group of customers. The three channels are deliberately independent: an
// announcement belongs in the bell, something the buyer must answer belongs in a ticket, and anything they
// need to see when they are not on the site belongs in their mailbox — most sends want one of the three,
// not all of them.
//
// The audience is never a guess: every change re-asks the server who it reaches, and the count sits next to
// the send button, because this is the one page where a careless click is measured in thousands of inboxes.

const segments: { key: BroadcastSegment; label: string; desc: string }[] = [
  { key: "All", label: "همه مشتریان", desc: "هر کاربری که مسدود نیست" },
  { key: "Buyers", label: "خریداران", desc: "حداقل یک سفارش ثبت کرده‌اند" },
  { key: "NonBuyers", label: "بدون خرید", desc: "ثبت‌نام کرده‌اند ولی خرید نکرده‌اند" },
  { key: "WalletHolders", label: "دارای موجودی کیف پول", desc: "پول بلااستفاده در حسابشان دارند" },
  { key: "Verified", label: "احراز هویت سطح ۲", desc: "مجاز به خرید محصولات محدود" },
  { key: "TelegramLinked", label: "متصل به تلگرام", desc: "حسابشان به ربات وصل است" },
  { key: "Tagged", label: "بر اساس برچسب", desc: "دسته‌بندی‌هایی که خودتان ساخته‌اید" },
  { key: "Picked", label: "انتخاب دستی", desc: "فقط کاربرانی که تیک می‌زنید" },
];

const priorities: { key: TicketPriority; label: string }[] = [
  { key: "Low", label: "کم" },
  { key: "Medium", label: "متوسط" },
  { key: "High", label: "زیاد" },
];

export default function AdminBroadcastPage() {
  const [segment, setSegment] = useState<BroadcastSegment>("All");
  const [tags, setTags] = useState<string[]>([]);
  const [knownTags, setKnownTags] = useState<string[]>([]);
  const [picked, setPicked] = useState<number[]>([]);
  const [users, setUsers] = useState<BroadcastPerson[]>([]);
  const [term, setTerm] = useState("");

  const [notification, setNotification] = useState(true);
  const [email, setEmail] = useState(false);
  const [ticket, setTicket] = useState(false);

  const [title, setTitle] = useState("");
  const [body, setBody] = useState("");
  const [link, setLink] = useState("");
  const [department, setDepartment] = useState("اطلاع‌رسانی");
  const [priority, setPriority] = useState<TicketPriority>("Medium");

  const [preview, setPreview] = useState<BroadcastPreview | null>(null);
  const [counting, setCounting] = useState(false);
  const [sending, setSending] = useState(false);
  const [note, setNote] = useState<{ ok: boolean; text: string } | null>(null);

  useEffect(() => {
    api.broadcast.tags().then(setKnownTags).catch(() => setKnownTags([]));
    api.broadcast.people().then(setUsers).catch(() => setUsers([]));
  }, []);

  const audience = useMemo(
    () => ({ segment, tags: segment === "Tagged" ? tags : [], userIds: segment === "Picked" ? picked : [] }),
    [segment, tags, picked],
  );

  // Re-counted on every change of the audience, never of the text: the number is about who, not what.
  const count = useCallback(async () => {
    setCounting(true);
    try {
      setPreview(await api.broadcast.preview(audience));
    } catch {
      setPreview(null);
    } finally {
      setCounting(false);
    }
  }, [audience]);
  useEffect(() => {
    count();
  }, [count]);

  const shown = useMemo(() => {
    const q = term.trim().toLowerCase();
    const list = q
      ? users.filter((u) => [u.name, u.email].some((v) => (v ?? "").toLowerCase().includes(q)))
      : users;
    return list.slice(0, 60);
  }, [users, term]);

  function toggleTag(tag: string) {
    setTags((prev) => (prev.includes(tag) ? prev.filter((t) => t !== tag) : [...prev, tag]));
  }
  function togglePicked(id: number) {
    setPicked((prev) => (prev.includes(id) ? prev.filter((p) => p !== id) : [...prev, id]));
  }

  async function send() {
    if (!title.trim() || !body.trim()) {
      setNote({ ok: false, text: "عنوان و متن پیام را بنویسید." });
      return;
    }
    if (!notification && !email && !ticket) {
      setNote({ ok: false, text: "حداقل یک روش ارسال را انتخاب کنید." });
      return;
    }
    const total = preview?.total ?? 0;
    if (total === 0) {
      setNote({ ok: false, text: "این انتخاب به هیچ کاربری نمی‌رسد." });
      return;
    }
    const ways = [notification && "اعلان", email && "ایمیل", ticket && "تیکت"].filter(Boolean).join(" و ");
    if (!confirm(`این پیام برای ${formatNumber(total)} کاربر از طریق ${ways} ارسال شود؟`)) return;

    setSending(true);
    setNote(null);
    try {
      const res = await api.broadcast.send({
        audience,
        channels: { notification, email, ticket },
        title: title.trim(),
        body: body.trim(),
        link: link.trim() || null,
        ticketDepartment: ticket ? department.trim() || null : null,
        ticketPriority: ticket ? priority : null,
      });
      const parts = [
        res.notified > 0 && `${formatNumber(res.notified)} اعلان`,
        res.ticketed > 0 && `${formatNumber(res.ticketed)} تیکت${res.queued ? " (در حال ساخت)" : ""}`,
        res.emailQueued > 0 && `${formatNumber(res.emailQueued)} ایمیل (در حال ارسال)`,
      ].filter(Boolean);
      setNote({ ok: true, text: `ارسال شد: ${parts.join(" · ")}` });
      setTitle("");
      setBody("");
      setLink("");
    } catch (e) {
      setNote({ ok: false, text: e instanceof Error ? e.message : "ارسال انجام نشد." });
    } finally {
      setSending(false);
    }
  }

  return (
    <div>
      <PageHeader
        title="پیام همگانی"
        desc="یک پیام، برای گروهی از کاربران — از طریق اعلان سایت، ایمیل یا تیکت پشتیبانی"
      />

      <div className="grid gap-5 lg:grid-cols-[1fr_340px]">
        <div className="space-y-5">
          {/* ── who ── */}
          <Card className="p-5">
            <h3 className="text-sm font-bold text-white">۱. چه کسانی پیام را بگیرند؟</h3>
            <div className="mt-4 grid gap-2 sm:grid-cols-2">
              {segments.map((s) => (
                <button
                  key={s.key}
                  onClick={() => setSegment(s.key)}
                  className={`rounded-xl border p-3 text-right transition ${
                    segment === s.key
                      ? "border-[#3a64f2] bg-[#3a64f2]/10"
                      : "border-white/10 bg-[#0d0d15] hover:border-white/25"
                  }`}
                >
                  <span className="block text-sm font-bold text-white">{s.label}</span>
                  <span className="mt-0.5 block text-[11px] leading-5 text-white/45">{s.desc}</span>
                </button>
              ))}
            </div>

            {segment === "Tagged" && (
              <div className="mt-4 rounded-xl border border-white/10 bg-[#0d0d15] p-4">
                <p className="text-xs text-white/50">
                  برچسب‌ها را در صفحه‌ی «مدیریت کاربران» روی هر کاربر می‌گذارید؛ اینجا فقط انتخاب می‌شوند.
                </p>
                <div className="mt-3 flex flex-wrap gap-2">
                  {knownTags.length === 0 && <span className="text-xs text-white/40">هنوز هیچ برچسبی ساخته نشده است.</span>}
                  {knownTags.map((t) => (
                    <button
                      key={t}
                      onClick={() => toggleTag(t)}
                      className={`rounded-lg border px-3 py-1.5 text-xs font-medium transition ${
                        tags.includes(t)
                          ? "border-[#e60053] bg-[#e60053]/15 text-white"
                          : "border-white/10 text-white/60 hover:border-white/30"
                      }`}
                    >
                      {t}
                    </button>
                  ))}
                </div>
              </div>
            )}

            {segment === "Picked" && (
              <div className="mt-4 rounded-xl border border-white/10 bg-[#0d0d15] p-4">
                <input
                  value={term}
                  onChange={(e) => setTerm(e.target.value)}
                  placeholder="جست‌وجوی نام، ایمیل یا کد کاربر"
                  className={inputCls}
                />
                <div className="mt-3 max-h-64 space-y-1 overflow-y-auto">
                  {shown.map((u) => (
                    <label
                      key={u.id}
                      className="flex cursor-pointer items-center gap-3 rounded-lg px-2 py-2 text-sm text-white/80 hover:bg-white/5"
                    >
                      <input
                        type="checkbox"
                        checked={picked.includes(u.id)}
                        onChange={() => togglePicked(u.id)}
                        className="h-4 w-4 accent-[#e60053]"
                      />
                      <span className="font-medium text-white">{u.name}</span>
                      <span className="text-xs text-white/40">{u.email || "بدون ایمیل"}</span>
                      {email && !u.canEmail && <span className="text-[10px] text-amber-400">بدون ایمیل تأییدشده</span>}
                    </label>
                  ))}
                  {shown.length === 0 && <p className="py-3 text-center text-xs text-white/40">کاربری پیدا نشد.</p>}
                </div>
                {picked.length > 0 && (
                  <button onClick={() => setPicked([])} className="mt-2 text-xs text-white/50 hover:text-white">
                    پاک کردن انتخاب‌ها ({formatNumber(picked.length)})
                  </button>
                )}
              </div>
            )}
          </Card>

          {/* ── how ── */}
          <Card className="p-5">
            <h3 className="text-sm font-bold text-white">۲. از چه راهی برسد؟</h3>
            <div className="mt-4 grid gap-2 sm:grid-cols-3">
              {[
                { on: notification, set: setNotification, label: "اعلان سایت", desc: "در زنگوله‌ی حساب کاربر" },
                { on: email, set: setEmail, label: "ایمیل", desc: "فقط ایمیل‌های تأییدشده" },
                { on: ticket, set: setTicket, label: "تیکت پشتیبانی", desc: "کاربر می‌تواند پاسخ بدهد" },
              ].map((c) => (
                <button
                  key={c.label}
                  onClick={() => c.set(!c.on)}
                  className={`rounded-xl border p-3 text-right transition ${
                    c.on ? "border-emerald-400/60 bg-emerald-400/10" : "border-white/10 bg-[#0d0d15] hover:border-white/25"
                  }`}
                >
                  <span className="block text-sm font-bold text-white">{c.on ? "✓ " : ""}{c.label}</span>
                  <span className="mt-0.5 block text-[11px] leading-5 text-white/45">{c.desc}</span>
                </button>
              ))}
            </div>
            {ticket && (
              <div className="mt-4 grid gap-4 sm:grid-cols-2">
                <Field label="دپارتمان تیکت">
                  <input value={department} onChange={(e) => setDepartment(e.target.value)} className={inputCls} />
                </Field>
                <Field label="اولویت تیکت">
                  <select value={priority} onChange={(e) => setPriority(e.target.value as TicketPriority)} className={inputCls}>
                    {priorities.map((p) => (
                      <option key={p.key} value={p.key}>{p.label}</option>
                    ))}
                  </select>
                </Field>
              </div>
            )}
          </Card>

          {/* ── what ── */}
          <Card className="p-5">
            <h3 className="text-sm font-bold text-white">۳. متن پیام</h3>
            <div className="mt-4 space-y-4">
              <Field label="عنوان">
                <input value={title} onChange={(e) => setTitle(e.target.value)} placeholder="مثلاً: تخفیف ویژه‌ی نوروز" className={inputCls} />
              </Field>
              <Field label="متن">
                <textarea
                  value={body}
                  onChange={(e) => setBody(e.target.value)}
                  rows={7}
                  placeholder="چیزی که می‌خواهید کاربران بخوانند…"
                  className={`${inputCls} h-auto py-3 leading-7`}
                />
              </Field>
              <Field label="لینک (اختیاری — فقط مسیر داخلی سایت، مثل /products)">
                <input value={link} onChange={(e) => setLink(e.target.value)} dir="ltr" placeholder="/products" className={`${inputCls} text-left`} />
              </Field>
            </div>
          </Card>
        </div>

        {/* ── the count, and the button ── */}
        <div className="space-y-5">
          <Card className="sticky top-4 p-5">
            <h3 className="text-sm font-bold text-white">این پیام به چند نفر می‌رسد؟</h3>
            <div className="mt-4 rounded-xl border border-white/10 bg-[#0d0d15] p-4 text-center">
              {counting ? (
                <Spinner className="mx-auto" />
              ) : (
                <>
                  <span className="block text-3xl font-black text-white">{formatNumber(preview?.total ?? 0)}</span>
                  <span className="mt-1 block text-xs text-white/45">کاربر</span>
                </>
              )}
            </div>
            {email && preview && (
              <p className="mt-3 text-xs leading-6 text-white/50">
                از این تعداد، {formatNumber(preview.emailable)} نفر ایمیل تأییدشده دارند و ایمیل فقط برای همین‌ها می‌رود.
                ارسال ایمیل در پس‌زمینه و با فاصله انجام می‌شود و برای فهرست بلند چند دقیقه طول می‌کشد.
              </p>
            )}
            {preview && preview.sample.length > 0 && (
              <div className="mt-3 space-y-1 text-[11px] text-white/45">
                <p className="text-white/60">نمونه:</p>
                {preview.sample.map((p) => (
                  <p key={p.id}>
                    {p.name}
                    {email && !p.canEmail && <span className="text-amber-400"> — بدون ایمیل تأییدشده</span>}
                  </p>
                ))}
              </div>
            )}

            <button
              onClick={send}
              disabled={sending || (preview?.total ?? 0) === 0}
              className="mt-5 flex h-12 w-full items-center justify-center gap-2 rounded-xl bg-gradient-to-l from-[#c2004a] to-[#e60053] text-sm font-bold text-white transition hover:brightness-110 disabled:opacity-40"
            >
              {sending ? <Spinner /> : "ارسال پیام"}
            </button>
            {note && (
              <p className={`mt-3 text-xs font-medium ${note.ok ? "text-emerald-400" : "text-rose-400"}`}>{note.text}</p>
            )}
          </Card>
        </div>
      </div>
    </div>
  );
}
