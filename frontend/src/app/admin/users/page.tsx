"use client";

import { useEffect, useMemo, useState } from "react";
import { api } from "@/lib/api";
import type { User, UserRole } from "@/lib/types";
import { formatToman, formatNumber } from "@/lib/format";
import { Card, PageHeader, Spinner, Toggle, StatusBadge, Drawer, DataTable, inputCls, type Column } from "@/components/admin/ui";
import { Pagination, usePaged } from "@/components/admin/Pagination";
import AdminIcon from "@/components/admin/AdminIcon";

const roleLabels: Record<UserRole, string> = { Customer: "کاربر", Support: "پشتیبانی", Admin: "مدیر" };
const roleOptions: UserRole[] = ["Customer", "Support", "Admin"];

// identity tier badge: 0 = just registered (red), 1 = bank card approved (yellow), 2 = full KYC (green).
const levelStyles = ["bg-rose-500/15 text-rose-400", "bg-amber-500/15 text-amber-300", "bg-emerald-500/15 text-emerald-400"];
const levelActiveStyles = [
  "border-rose-500/50 bg-rose-500/15 text-rose-300",
  "border-amber-500/50 bg-amber-500/15 text-amber-300",
  "border-emerald-500/50 bg-emerald-500/15 text-emerald-300",
];
const levelLabel = (n: number) => `سطح ${["۰", "۱", "۲"][n] ?? n}`;

type RoleFilter = UserRole | "all";
type StatusFilter = "all" | "active" | "blocked";

type Draft = { name: string; email: string; phone: string; role: UserRole; verificationLevel: number; blocked: boolean; note: string; tags: string[] };

export default function AdminUsersPage() {
  const [users, setUsers] = useState<User[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");

  const [search, setSearch] = useState("");
  const [roleFilter, setRoleFilter] = useState<RoleFilter>("all");
  const [statusFilter, setStatusFilter] = useState<StatusFilter>("all");

  const [selected, setSelected] = useState<User | null>(null);

  async function load() {
    try {
      setUsers(await api.users.list());
    } catch (e) {
      setError(e instanceof Error ? e.message : "خطا در بارگذاری کاربران");
    } finally {
      setLoading(false);
    }
  }

  useEffect(() => {
    load();
  }, []);

  const stats = useMemo(
    () => ({
      total: users.length,
      active: users.filter((u) => !u.blocked).length,
      blocked: users.filter((u) => u.blocked).length,
      verified: users.filter((u) => u.verified).length,
    }),
    [users],
  );

  const filtered = useMemo(() => {
    const term = search.trim().toLowerCase();
    return users.filter((u) => {
      if (roleFilter !== "all" && u.role !== roleFilter) return false;
      if (statusFilter === "active" && u.blocked) return false;
      if (statusFilter === "blocked" && !u.blocked) return false;
      if (term) {
        const hay = `${u.name} ${u.email} ${u.phone} ${u.code}`.toLowerCase();
        if (!hay.includes(term)) return false;
      }
      return true;
    });
  }, [users, search, roleFilter, statusFilter]);

  const { page, setPage, totalPages, slice, total, pageSize } = usePaged(filtered, 15);

  function applyUser(updated: User) {
    setUsers((prev) => prev.map((u) => (u.id === updated.id ? updated : u)));
    setSelected((prev) => (prev && prev.id === updated.id ? updated : prev));
  }

  async function removeUser(u: User) {
    if (!confirm(`کاربر «${u.name}» حذف شود؟`)) return;
    try {
      await api.users.remove(u.id);
    } catch (e) {
      // A customer with a payment on record is refused with a reason; without this the click just did nothing.
      alert(e instanceof Error ? e.message : "حذف کاربر ناموفق بود.");
      return;
    }
    setUsers((prev) => prev.filter((x) => x.id !== u.id));
    setSelected(null);
  }

  const columns: Column<User>[] = [
    {
      header: "کاربر",
      primary: true,
      cell: (u) => (
        <div className="flex items-center gap-3">
          {u.avatar ? (
            <img src={u.avatar} alt={u.name} className="h-10 w-10 shrink-0 rounded-full object-cover" />
          ) : (
            <span className="grid h-10 w-10 shrink-0 place-items-center rounded-full bg-gradient-to-br from-[#6d28d9] to-[#e60053] text-sm font-bold text-white">
              {u.name.charAt(0)}
            </span>
          )}
          <div>
            <p className="flex items-center gap-2 font-medium">
              {u.name}
              <span className={`rounded px-1.5 py-0.5 text-[10px] font-bold ${levelStyles[u.verificationLevel] ?? levelStyles[0]}`}>
                {levelLabel(u.verificationLevel)}
              </span>
            </p>
            <p className="font-mono text-xs text-white/40">{u.code}</p>
          </div>
        </div>
      ),
    },
    {
      header: "تماس",
      cell: (u) => (
        <div className="leading-tight">
          <p className="text-white/65" dir="ltr">{u.email}</p>
          <p className="text-xs text-white/40" dir="ltr">{u.phone}</p>
        </div>
      ),
    },
    { header: "نقش", cell: (u) => <StatusBadge status={roleLabels[u.role]} /> },
    { header: "سفارش‌ها", td: "text-white/70", cell: (u) => formatNumber(u.orders) },
    { header: "کیف پول", cell: (u) => formatToman(u.wallet) },
    { header: "وضعیت", cell: (u) => <StatusBadge status={u.blocked ? "مسدود" : "فعال"} /> },
    {
      header: "عملیات",
      full: true,
      cell: (u) => (
        <button
          onClick={() => setSelected(u)}
          className="w-full rounded-lg border border-white/10 px-3 py-2 text-xs font-medium text-white/75 transition hover:border-[#3a64f2]/50 hover:text-[#6f93ff] lg:w-auto lg:py-1.5"
        >
          مدیریت
        </button>
      ),
    },
  ];

  const statCards = [
    { label: "کل کاربران", value: stats.total, icon: "users", accent: "#3a64f2" },
    { label: "فعال", value: stats.active, icon: "shield", accent: "#22c55e" },
    { label: "مسدود", value: stats.blocked, icon: "shield", accent: "#f43f5e" },
    { label: "احراز هویت‌شده", value: stats.verified, icon: "shield", accent: "#a855f7" },
  ];

  return (
    <div>
      <PageHeader title="مدیریت کاربران" desc="مشاهده و کنترل کامل حساب‌های کاربری" />

      <div className="mb-6 grid gap-4 sm:grid-cols-2 xl:grid-cols-4">
        {statCards.map((s) => (
          <Card key={s.label} className="flex items-center gap-4 p-5">
            <div className="grid h-11 w-11 place-items-center rounded-xl" style={{ background: `${s.accent}1f`, color: s.accent }}>
              <AdminIcon name={s.icon} className="h-5 w-5" />
            </div>
            <div>
              <p className="text-2xl font-bold text-white">{formatNumber(s.value)}</p>
              <p className="text-sm text-white/50">{s.label}</p>
            </div>
          </Card>
        ))}
      </div>

      <div className="mb-5 flex flex-wrap items-center gap-3">
        <div className="flex h-11 min-w-[220px] flex-1 items-center gap-2 rounded-xl border border-white/10 bg-white/5 px-4 text-white/50">
          <AdminIcon name="search" className="h-4 w-4" />
          <input
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder="جستجوی نام، ایمیل، شماره..."
            className="w-full bg-transparent text-sm text-white placeholder:text-white/40 focus:outline-none"
          />
        </div>

        <div className="flex rounded-xl border border-white/10 bg-white/5 p-1">
          {([["all", "همه نقش‌ها"], ["Customer", "کاربر"], ["Support", "پشتیبانی"], ["Admin", "مدیر"]] as [RoleFilter, string][]).map(
            ([key, label]) => (
              <button
                key={key}
                onClick={() => setRoleFilter(key)}
                className={`rounded-lg px-3.5 py-1.5 text-sm font-medium transition ${
                  roleFilter === key ? "bg-white/10 text-white" : "text-white/55 hover:text-white"
                }`}
              >
                {label}
              </button>
            ),
          )}
        </div>

        <div className="flex rounded-xl border border-white/10 bg-white/5 p-1">
          {([["all", "همه"], ["active", "فعال"], ["blocked", "مسدود"]] as [StatusFilter, string][]).map(([key, label]) => (
            <button
              key={key}
              onClick={() => setStatusFilter(key)}
              className={`rounded-lg px-3.5 py-1.5 text-sm font-medium transition ${
                statusFilter === key ? "bg-white/10 text-white" : "text-white/55 hover:text-white"
              }`}
            >
              {label}
            </button>
          ))}
        </div>
      </div>

      {loading ? (
        <div className="grid place-items-center py-24">
          <Spinner className="h-8 w-8" />
        </div>
      ) : error ? (
        <Card className="p-8 text-center text-rose-400">{error}</Card>
      ) : (
        <>
          <Card className="overflow-hidden">
            <DataTable columns={columns} rows={slice} rowKey={(u) => u.id} minWidth={860} empty="کاربری یافت نشد" />
          </Card>
          <Pagination page={page} totalPages={totalPages} total={total} pageSize={pageSize} onPage={setPage} />
        </>
      )}

      <UserDrawer user={selected} onClose={() => setSelected(null)} onApply={applyUser} onDelete={removeUser} />
    </div>
  );
}

function UserDrawer({
  user,
  onClose,
  onApply,
  onDelete,
}: {
  user: User | null;
  onClose: () => void;
  onApply: (u: User) => void;
  onDelete: (u: User) => void;
}) {
  const [draft, setDraft] = useState<Draft | null>(null);
  const [saving, setSaving] = useState(false);
  const [saveError, setSaveError] = useState("");
  const [walletAmount, setWalletAmount] = useState(0);
  const [walletReason, setWalletReason] = useState("");
  const [walletBusy, setWalletBusy] = useState(false);
  const [verifyBusy, setVerifyBusy] = useState(false);
  const [verifyMessage, setVerifyMessage] = useState("");

  useEffect(() => {
    if (user) {
      setDraft({
        name: user.name,
        email: user.email,
        phone: user.phone,
        role: user.role,
        verificationLevel: user.verificationLevel,
        blocked: user.blocked,
        note: user.note ?? "",
        tags: user.tags ?? [],
      });
      setWalletAmount(0);
      setWalletReason("");
      setVerifyMessage("");
    } else {
      setDraft(null);
    }
  }, [user]);

  const set = <K extends keyof Draft>(key: K, value: Draft[K]) =>
    setDraft((prev) => (prev ? { ...prev, [key]: value } : prev));

  async function save() {
    if (!user || !draft) return;
    setSaving(true);
    setSaveError("");
    try {
      // The tier is sent only when this drawer actually changed it. Posting the snapshot it opened with
      // would re-apply a level that may already be stale — and a lower level revokes the card/KYC behind it,
      // so saving an unrelated field could silently undo an approval made after the list was loaded.
      const { verificationLevel, ...rest } = draft;
      const body = verificationLevel === user.verificationLevel ? rest : draft;
      onApply(await api.users.update(user.id, body));
    } catch (e) {
      // The server refuses a malformed address and one already taken by another account. Swallowing that
      // left the operator looking at an unchanged row with no idea why — the same silence whether the save
      // worked or not.
      setSaveError(e instanceof Error ? e.message : "ذخیره تغییرات ناموفق بود.");
    } finally {
      setSaving(false);
    }
  }

  async function resendVerification() {
    if (!user) return;
    setVerifyBusy(true);
    setVerifyMessage("");
    try {
      await api.users.sendVerification(user.id);
      setVerifyMessage("لینک تأیید به ایمیل کاربر ارسال شد.");
    } catch (e) {
      setVerifyMessage(e instanceof Error ? e.message : "ارسال لینک تأیید ناموفق بود.");
    } finally {
      setVerifyBusy(false);
    }
  }

  async function adjust(sign: 1 | -1) {
    if (!user || walletAmount <= 0 || !walletReason.trim()) return;
    setWalletBusy(true);
    try {
      onApply(await api.users.adjustWallet(user.id, { amount: sign * walletAmount, reason: walletReason.trim() }));
      setWalletAmount(0);
      setWalletReason("");
    } finally {
      setWalletBusy(false);
    }
  }

  return (
    <Drawer open={!!user} onClose={onClose} title="مدیریت کاربر">
      {user && draft && (
        <div className="space-y-6">
          <div className="flex items-center gap-3">
            {user.avatar ? (
              <img src={user.avatar} alt={user.name} className="h-14 w-14 shrink-0 rounded-full object-cover" />
            ) : (
              <span className="grid h-14 w-14 shrink-0 place-items-center rounded-full bg-gradient-to-br from-[#6d28d9] to-[#e60053] text-lg font-bold text-white">
                {user.name.charAt(0)}
              </span>
            )}
            <div>
              <p className="text-lg font-bold text-white">{user.name}</p>
              <p className="font-mono text-xs text-white/40">{user.code} · عضویت {user.joinedAt}</p>
            </div>
          </div>

          <div className="grid grid-cols-2 gap-3">
            <div className="rounded-xl bg-white/[0.03] p-3">
              <p className="text-xs text-white/40">مجموع خرید</p>
              <p className="mt-1 text-sm font-bold text-white">{formatToman(user.totalSpent)}</p>
            </div>
            <div className="rounded-xl bg-white/[0.03] p-3">
              <p className="text-xs text-white/40">تعداد سفارش</p>
              <p className="mt-1 text-sm font-bold text-white">{formatNumber(user.orders)}</p>
            </div>
          </div>

          <div className="grid gap-4">
            <label>
              <span className="mb-2 block text-sm text-white/70">نام</span>
              <input value={draft.name} onChange={(e) => set("name", e.target.value)} className={inputCls} />
            </label>
            <label>
              <span className="mb-2 flex items-center justify-between text-sm text-white/70">
                ایمیل
                {user.email && (
                  <span className={`rounded-md px-2 py-0.5 text-[11px] font-bold ${user.emailVerified ? "bg-emerald-500/15 text-emerald-400" : "bg-amber-500/15 text-amber-400"}`}>
                    {user.emailVerified ? "تأیید شده" : "تأیید نشده"}
                  </span>
                )}
              </span>
              <input value={draft.email} onChange={(e) => set("email", e.target.value)} dir="ltr" className={`${inputCls} text-left`} />
              <span className="mt-2 block text-[11px] leading-5 text-white/40">
                با ثبت ایمیل جدید، لینک تأیید خودکار برای آن ارسال می‌شود و تا تأیید، کاربر امکان ثبت سفارش ندارد.
              </span>
            </label>
            {user.email && !user.emailVerified && draft.email.trim() === user.email && (
              <button
                type="button"
                onClick={resendVerification}
                disabled={verifyBusy}
                className="flex h-10 items-center justify-center gap-2 rounded-xl border border-white/10 text-sm text-white/75 transition hover:border-white/25 hover:text-white disabled:opacity-40"
              >
                {verifyBusy ? <Spinner /> : "ارسال مجدد لینک تأیید ایمیل"}
              </button>
            )}
            {verifyMessage && <p className="text-xs text-white/60">{verifyMessage}</p>}
            <label>
              <span className="mb-2 block text-sm text-white/70">شماره تماس</span>
              <input value={draft.phone} onChange={(e) => set("phone", e.target.value)} dir="ltr" className={`${inputCls} text-left`} />
            </label>
            <label>
              <span className="mb-2 block text-sm text-white/70">نقش</span>
              <select value={draft.role} onChange={(e) => set("role", e.target.value as UserRole)} className={inputCls}>
                {roleOptions.map((r) => (
                  <option key={r} value={r} className="bg-[#15151f]">{roleLabels[r]}</option>
                ))}
              </select>
            </label>
          </div>

          <div className="grid gap-1 rounded-xl bg-white/[0.03] p-2">
            <div className="px-2 py-2.5">
              <span className="mb-2 block text-sm text-white/80">سطح احراز هویت</span>
              <div className="flex gap-2">
                {[0, 1, 2].map((n) => (
                  <button
                    key={n}
                    type="button"
                    onClick={() => set("verificationLevel", n)}
                    className={`flex-1 rounded-lg border px-2 py-2 text-xs font-bold transition ${
                      draft.verificationLevel === n ? levelActiveStyles[n] : "border-white/10 text-white/55 hover:text-white"
                    }`}
                  >
                    {levelLabel(n)}
                  </button>
                ))}
              </div>
              <p className="mt-2 text-[11px] leading-5 text-white/40">
                کاهش سطح، کارت یا احراز هویت تأییدشدهٔ مربوط را لغو می‌کند و کاربر باید دوباره احراز کند.
              </p>
            </div>
            <label className="flex cursor-pointer items-center justify-between px-2 py-2.5">
              <span className="text-sm text-white/80">حساب مسدود است</span>
              <Toggle checked={draft.blocked} onChange={(v) => set("blocked", v)} />
            </label>
          </div>

          <div className="rounded-xl border border-white/8 p-4">
            <p className="mb-3 text-sm font-bold text-white">کیف پول · موجودی فعلی {formatToman(user.wallet)}</p>
            <div className="flex items-center gap-2">
              <input
                type="number"
                dir="ltr"
                value={walletAmount}
                onChange={(e) => setWalletAmount(Math.max(0, Number(e.target.value)))}
                placeholder="مبلغ"
                className={`${inputCls} h-10 flex-1 text-left`}
              />
              <button
                onClick={() => adjust(1)}
                disabled={walletBusy || walletAmount <= 0 || !walletReason.trim()}
                className="grid h-10 w-20 place-items-center rounded-xl bg-emerald-500/15 text-sm font-bold text-emerald-400 transition hover:bg-emerald-500/25 disabled:opacity-40"
              >
                {walletBusy ? <Spinner /> : "شارژ"}
              </button>
              <button
                onClick={() => adjust(-1)}
                disabled={walletBusy || walletAmount <= 0 || !walletReason.trim()}
                className="grid h-10 w-20 place-items-center rounded-xl bg-rose-500/15 text-sm font-bold text-rose-400 transition hover:bg-rose-500/25 disabled:opacity-40"
              >
                کسر
              </button>
            </div>
            {/* Mandatory — the backend now records every manual adjustment against a reason so it's auditable. */}
            <input
              value={walletReason}
              onChange={(e) => setWalletReason(e.target.value)}
              placeholder="دلیل اصلاح موجودی (الزامی)"
              className={`${inputCls} mt-2 h-10 w-full`}
            />
          </div>

          {/* Labels are what the broadcast page addresses people by, so they are edited where the customer
              is: typing one here is how a group comes into being. */}
          <label>
            <span className="mb-2 block text-sm text-white/70">برچسب‌ها (دسته‌بندی کاربر)</span>
            <input
              value={draft.tags.join("، ")}
              onChange={(e) => set("tags", e.target.value.split(/[،,]/).map((t) => t.trim()).filter(Boolean))}
              className={inputCls}
              placeholder="مثلاً: مشتری ویژه، عمده‌فروش"
            />
            <span className="mt-1.5 block text-[11px] leading-5 text-white/40">
              با ویرگول از هم جدا کنید. از صفحه‌ی «پیام همگانی» می‌توانید برای هر برچسب جداگانه پیام بفرستید.
            </span>
          </label>

          <label>
            <span className="mb-2 block text-sm text-white/70">یادداشت داخلی</span>
            <textarea
              rows={3}
              value={draft.note}
              onChange={(e) => set("note", e.target.value)}
              className={`${inputCls} h-auto py-3`}
              placeholder="یادداشت برای تیم پشتیبانی..."
            />
          </label>

          {saveError && (
            <p className="rounded-xl border border-rose-500/30 bg-rose-500/[0.08] px-4 py-3 text-sm text-rose-300">{saveError}</p>
          )}

          <div className="flex gap-3">
            <button
              onClick={save}
              disabled={saving}
              className="flex h-11 flex-1 items-center justify-center gap-2 rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] text-sm font-bold text-white transition hover:brightness-110"
            >
              {saving ? <Spinner /> : "ذخیره تغییرات"}
            </button>
            <button
              onClick={() => onDelete(user)}
              className="grid h-11 w-11 place-items-center rounded-xl border border-white/10 text-white/55 transition hover:border-rose-500/50 hover:text-rose-400"
            >
              <AdminIcon name="trash" className="h-5 w-5" />
            </button>
          </div>
        </div>
      )}
    </Drawer>
  );
}
