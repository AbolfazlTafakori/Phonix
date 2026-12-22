"use client";

import { useEffect, useMemo, useState } from "react";
import { api } from "@/lib/api";
import type { Ticket, TicketStatus, User } from "@/lib/types";
import { formatNumber } from "@/lib/format";
import { ticketStatusLabel } from "@/lib/labels";
import { Card, PageHeader, Spinner, StatusBadge, inputCls } from "@/components/admin/ui";
import AdminIcon from "@/components/admin/AdminIcon";
import ImageField from "@/components/admin/ImageField";

type Filter = "all" | TicketStatus;

export default function AdminTicketsPage() {
  const [tickets, setTickets] = useState<Ticket[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [filter, setFilter] = useState<Filter>("Open");
  const [dept, setDept] = useState<string>("all");
  const [selected, setSelected] = useState<Ticket | null>(null);
  const [reply, setReply] = useState("");
  const [replyAttachment, setReplyAttachment] = useState("");
  const [busy, setBusy] = useState(false);
  const [composing, setComposing] = useState(false);

  useEffect(() => {
    (async () => {
      try {
        setTickets(await api.tickets.list());
      } catch (e) {
        setError(e instanceof Error ? e.message : "خطا در بارگذاری");
      } finally {
        setLoading(false);
      }
    })();
  }, []);

  const counts = useMemo(
    () => ({
      Open: tickets.filter((t) => t.status === "Open").length,
      Answered: tickets.filter((t) => t.status === "Answered").length,
      Closed: tickets.filter((t) => t.status === "Closed").length,
    }),
    [tickets],
  );
  const shown = tickets
    .filter((t) => filter === "all" || t.status === filter)
    .filter((t) => dept === "all" || t.department === dept);

  // Departments present across the tickets, so the filter always reflects what actually exists.
  const departments = useMemo(
    () => Array.from(new Set(tickets.map((t) => t.department).filter(Boolean))),
    [tickets],
  );

  function apply(t: Ticket) {
    setTickets((p) => p.map((x) => (x.id === t.id ? t : x)));
    setSelected(t);
  }

  async function sendReply() {
    if (!selected || (!reply.trim() && !replyAttachment)) return;
    setBusy(true);
    try {
      apply(await api.tickets.reply(selected.id, reply.trim() || "(فایل پیوست)", true, replyAttachment || undefined));
      setReply("");
      setReplyAttachment("");
    } finally {
      setBusy(false);
    }
  }
  async function close(t: Ticket) {
    setBusy(true);
    try {
      await api.tickets.close(t.id);
      const updated = { ...t, status: "Closed" as TicketStatus };
      setTickets((p) => p.map((x) => (x.id === t.id ? updated : x)));
      setSelected(updated);
    } finally {
      setBusy(false);
    }
  }

  const filters: { key: Filter; label: string; count?: number }[] = [
    { key: "Open", label: "باز", count: counts.Open },
    { key: "Answered", label: "پاسخ داده شده", count: counts.Answered },
    { key: "Closed", label: "بسته شده", count: counts.Closed },
    { key: "all", label: "همه" },
  ];

  function onCreated(t: Ticket) {
    setTickets((p) => [t, ...p]);
    setComposing(false);
    setFilter("all");
    setSelected(t);
  }

  return (
    <div>
      <PageHeader
        title="تیکت‌های پشتیبانی"
        desc="پاسخ به کاربران و مدیریت تیکت‌ها"
        action={
          !selected && (
            <button
              onClick={() => setComposing((v) => !v)}
              className="flex items-center gap-2 rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] px-5 py-2.5 text-sm font-bold text-white transition hover:brightness-110"
            >
              <AdminIcon name="plus" className="h-4 w-4" />
              تیکت جدید برای کاربر
            </button>
          )
        }
      />

      {composing && !selected && <NewTicketForm onCreated={onCreated} onCancel={() => setComposing(false)} />}

      {selected ? (
        <Card className="p-5">
          <button onClick={() => setSelected(null)} className="mb-4 text-sm text-[#e60053] hover:underline">→ بازگشت به لیست</button>
          <div className="flex items-center justify-between border-b border-white/8 pb-3">
            <div>
              <p className="font-bold text-white">{selected.subject}</p>
              <p className="text-xs text-white/40">{selected.code} · {selected.userName} · {selected.department}</p>
            </div>
            <StatusBadge status={ticketStatusLabel[selected.status]} />
          </div>

          {selected.attachment && (
            <a href={selected.attachment} target="_blank" rel="noreferrer" className="mt-3 inline-flex items-center gap-2 rounded-lg border border-white/10 px-3 py-2 text-xs font-bold text-[#6f93ff] transition hover:bg-white/5">
              <AdminIcon name="image" className="h-4 w-4" />
              مشاهده فایل پیوست کاربر
            </a>
          )}

          <div className="mt-4 space-y-3">
            {selected.messages.map((m, i) => (
              <div key={i} className={`rounded-xl p-3 ${m.isAdmin ? "border-r-2 border-[#e60053]/40 bg-white/[0.03]" : "bg-[#0d0d15]"}`}>
                <p className={`text-xs font-bold ${m.isAdmin ? "text-[#ff5a8a]" : "text-white/70"}`}>{m.author} · {m.date}</p>
                <p className="mt-1.5 text-sm leading-7 text-white/80">{m.body}</p>
                {m.attachment && (
                  <a href={m.attachment} target="_blank" rel="noreferrer" className="mt-2 inline-flex items-center gap-2 rounded-lg border border-white/10 px-3 py-1.5 text-xs font-bold text-[#6f93ff] transition hover:bg-white/5">
                    <AdminIcon name="image" className="h-3.5 w-3.5" />
                    مشاهده فایل پیوست
                  </a>
                )}
              </div>
            ))}
          </div>

          {selected.status !== "Closed" && (
            <>
              <div className="mt-4 flex items-start gap-2">
                <textarea value={reply} onChange={(e) => setReply(e.target.value)} rows={2} placeholder="پاسخ پشتیبانی..." className="flex-1 rounded-xl border border-white/10 bg-[#0d0d15] px-3 py-2 text-sm text-white outline-none focus:border-[#3a64f2]" />
                <button onClick={sendReply} disabled={busy} className="grid h-10 w-20 place-items-center rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] text-sm font-bold text-white disabled:opacity-60">{busy ? <Spinner /> : "ارسال"}</button>
              </div>
              <div className="mt-2">
                <span className="mb-1 block text-xs text-white/50">فایل پیوست (اختیاری)</span>
                <div className="w-[110px]">
                  <ImageField value={replyAttachment} onChange={setReplyAttachment} aspect="square" />
                </div>
              </div>
              <button onClick={() => close(selected)} disabled={busy} className="mt-3 rounded-lg border border-white/10 px-4 py-2 text-xs font-bold text-white/70 transition hover:bg-white/5">بستن تیکت</button>
            </>
          )}
        </Card>
      ) : (
        <>
          <div className="mb-5 flex flex-wrap gap-2">
            {filters.map((f) => (
              <button
                key={f.key}
                onClick={() => setFilter(f.key)}
                className={`flex items-center gap-2 rounded-full border px-4 py-1.5 text-sm font-medium transition ${
                  filter === f.key ? "border-transparent bg-white/10 text-white" : "border-white/10 text-white/60 hover:text-white"
                }`}
              >
                {f.label}
                {f.count ? <span className="rounded-full bg-[#e60053]/20 px-1.5 text-[11px] font-bold text-[#ff5a8a]">{formatNumber(f.count)}</span> : null}
              </button>
            ))}
          </div>

          {departments.length > 0 && (
            <div className="mb-5 flex flex-wrap items-center gap-2">
              <span className="text-xs text-white/40">دپارتمان:</span>
              {[{ key: "all", label: "همه" }, ...departments.map((d) => ({ key: d, label: d }))].map((d) => (
                <button
                  key={d.key}
                  onClick={() => setDept(d.key)}
                  className={`rounded-full border px-3.5 py-1 text-xs font-medium transition ${
                    dept === d.key ? "border-transparent bg-white/10 text-white" : "border-white/10 text-white/60 hover:text-white"
                  }`}
                >
                  {d.label}
                </button>
              ))}
            </div>
          )}

          {loading ? (
            <div className="grid place-items-center py-24"><Spinner className="h-8 w-8" /></div>
          ) : error ? (
            <Card className="p-8 text-center text-rose-400">{error}</Card>
          ) : shown.length === 0 ? (
            <Card className="p-12 text-center text-white/40">تیکتی در این وضعیت نیست</Card>
          ) : (
            <div className="space-y-3">
              {shown.map((t) => (
                <button key={t.id} onClick={() => setSelected(t)} className="flex w-full items-center justify-between gap-3 rounded-2xl border border-white/8 bg-[#15151f]/80 p-4 text-right transition hover:border-white/20">
                  <div>
                    <p className="font-bold text-white">{t.subject}</p>
                    <p className="text-xs text-white/40">{t.code} · {t.userName} · {t.department} · {t.date}</p>
                  </div>
                  <StatusBadge status={ticketStatusLabel[t.status]} />
                </button>
              ))}
            </div>
          )}
        </>
      )}
    </div>
  );
}

function NewTicketForm({ onCreated, onCancel }: { onCreated: (t: Ticket) => void; onCancel: () => void }) {
  // The recipient is searched and then picked, rather than typed and matched exactly. An exact username was
  // the only thing accepted here before, which is also the one field the user search did not look at — so
  // every attempt ended in "no such user". Picking from the results also means a ticket meant for one
  // customer can no longer land on another who happens to share a handle.
  const [query, setQuery] = useState("");
  const [results, setResults] = useState<User[]>([]);
  const [searching, setSearching] = useState(false);
  const [picked, setPicked] = useState<User | null>(null);
  const [subject, setSubject] = useState("");
  const [department, setDepartment] = useState("فنی");
  const [body, setBody] = useState("");
  const [attachment, setAttachment] = useState("");
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState("");

  // Searches by anything the panel shows: username, name, customer code, e-mail or phone.
  useEffect(() => {
    const term = query.trim();
    if (picked || term.length < 2) { setResults([]); setSearching(false); return; }
    let cancelled = false;
    setSearching(true);
    const timer = setTimeout(async () => {
      try {
        const list = await api.users.list({ search: term });
        if (!cancelled) setResults(list.slice(0, 8));
      } catch {
        if (!cancelled) setResults([]);
      } finally {
        if (!cancelled) setSearching(false);
      }
    }, 300);
    return () => { cancelled = true; clearTimeout(timer); };
  }, [query, picked]);

  async function submit() {
    setError("");
    if (!picked) { setError("ابتدا کاربر گیرنده را انتخاب کنید."); return; }
    if (!subject.trim() || !body.trim()) {
      setError("موضوع و متن پیام الزامی است.");
      return;
    }
    setBusy(true);
    try {
      const ticket = await api.tickets.createForUser({ userId: picked.id, subject: subject.trim(), department, body: body.trim(), attachment: attachment || undefined });
      onCreated(ticket);
    } catch (e) {
      setError(e instanceof Error ? e.message : "خطا در ایجاد تیکت");
    } finally {
      setBusy(false);
    }
  }

  return (
    <Card className="mb-5 space-y-4 p-5">
      <div className="flex items-center justify-between">
        <p className="font-bold text-white">باز کردن تیکت برای یک کاربر</p>
        <button onClick={onCancel} className="text-sm text-white/50 hover:text-white">انصراف</button>
      </div>
      <div className="grid gap-4 sm:grid-cols-2">
        <div>
          <span className="mb-2 block text-sm text-white/70">کاربر گیرنده</span>
          {picked ? (
            <div className="flex h-11 items-center justify-between gap-2 rounded-xl border border-emerald-500/30 bg-emerald-500/10 px-3">
              <span className="min-w-0 truncate text-sm text-white">
                {picked.name || picked.username} <span className="text-white/45" dir="ltr">({picked.username} · {picked.code})</span>
              </span>
              <button onClick={() => { setPicked(null); setQuery(""); }} className="shrink-0 text-xs text-white/50 hover:text-white">تغییر</button>
            </div>
          ) : (
            <>
              <input
                value={query}
                onChange={(e) => setQuery(e.target.value)}
                placeholder="نام کاربری، نام، کد کاربر، ایمیل یا موبایل"
                className={inputCls}
              />
              {query.trim().length >= 2 && (
                <div className="mt-2 max-h-48 overflow-y-auto rounded-xl border border-white/10 bg-[#0d0d15]">
                  {searching ? (
                    <p className="px-3 py-3 text-xs text-white/40">در حال جست‌وجو…</p>
                  ) : results.length === 0 ? (
                    <p className="px-3 py-3 text-xs text-white/40">کاربری پیدا نشد.</p>
                  ) : (
                    results.map((u) => (
                      <button
                        key={u.id}
                        onClick={() => setPicked(u)}
                        className="block w-full px-3 py-2 text-right text-sm text-white/80 transition hover:bg-white/5"
                      >
                        {u.name || u.username} <span className="text-white/40" dir="ltr">({u.username} · {u.code})</span>
                      </button>
                    ))
                  )}
                </div>
              )}
            </>
          )}
        </div>
        <label>
          <span className="mb-2 block text-sm text-white/70">دپارتمان</span>
          <select value={department} onChange={(e) => setDepartment(e.target.value)} className={inputCls}>
            {["فنی", "مالی"].map((d) => <option key={d} value={d} className="bg-[#15151f]">{d}</option>)}
          </select>
        </label>
      </div>
      <label className="block">
        <span className="mb-2 block text-sm text-white/70">موضوع</span>
        <input value={subject} onChange={(e) => setSubject(e.target.value)} className={inputCls} />
      </label>
      <label className="block">
        <span className="mb-2 block text-sm text-white/70">متن پیام</span>
        <textarea value={body} onChange={(e) => setBody(e.target.value)} rows={3} className="w-full rounded-xl border border-white/10 bg-[#0d0d15] px-3 py-2 text-sm text-white outline-none focus:border-[#3a64f2]" />
      </label>
      <div>
        <span className="mb-2 block text-sm text-white/70">فایل پیوست (اختیاری)</span>
        <div className="w-[110px]">
          <ImageField value={attachment} onChange={setAttachment} aspect="square" />
        </div>
      </div>
      {error && <p className="text-sm text-rose-400">{error}</p>}
      <button
        onClick={submit}
        disabled={busy || !picked}
        className="flex h-11 w-full items-center justify-center gap-2 rounded-xl bg-gradient-to-l from-[#e60053] to-[#9c0038] text-sm font-bold text-white transition hover:brightness-110 disabled:opacity-60 sm:w-auto sm:px-8"
      >
        {busy ? <Spinner /> : "ارسال تیکت به کاربر"}
      </button>
    </Card>
  );
}
