"use client";

import { useEffect, useState } from "react";
import { api } from "@/lib/api";
import type { PaymentMethod, PaymentMethodInput, PaymentSettings, PaymentType, ResidSettings } from "@/lib/types";
import { formatToman } from "@/lib/format";
import { Card, PageHeader, Spinner, Toggle, Field, inputCls } from "@/components/admin/ui";
import AdminIcon from "@/components/admin/AdminIcon";

const typeLabels: Record<PaymentType, string> = { Card: "کارت بانکی", Crypto: "ارز دیجیتال", Gateway: "درگاه پرداخت" };
const typeOptions: PaymentType[] = ["Card", "Crypto", "Gateway"];

const valueLabel: Record<PaymentType, string> = { Card: "شماره کارت", Crypto: "آدرس کیف پول", Gateway: "شناسه درگاه" };
const networkLabel: Record<PaymentType, string> = { Card: "بانک", Crypto: "شبکه", Gateway: "ارائه‌دهنده" };

export default function AdminPaymentsPage() {
  const [methods, setMethods] = useState<PaymentMethod[]>([]);
  const [drafts, setDrafts] = useState<Record<number, PaymentMethodInput>>({});
  const [settings, setSettings] = useState<PaymentSettings | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState("");
  const [busy, setBusy] = useState<number | null>(null);
  const [adding, setAdding] = useState(false);

  useEffect(() => {
    (async () => {
      try {
        const [m, s] = await Promise.all([api.paymentMethods.list(), api.paymentSettings.get()]);
        setMethods(m);
        setDrafts(Object.fromEntries(m.map((x) => [x.id, stripId(x)])));
        setSettings(s);
      } catch (e) {
        setError(e instanceof Error ? e.message : "خطا در بارگذاری");
      } finally {
        setLoading(false);
      }
    })();
  }, []);

  const setField = <K extends keyof PaymentMethodInput>(id: number, key: K, value: PaymentMethodInput[K]) =>
    setDrafts((p) => ({ ...p, [id]: { ...p[id], [key]: value } }));
  const dirty = (m: PaymentMethod) => JSON.stringify(drafts[m.id]) !== JSON.stringify(stripId(m));

  async function save(m: PaymentMethod) {
    setBusy(m.id);
    try {
      const u = await api.paymentMethods.update(m.id, drafts[m.id]);
      setMethods((p) => p.map((x) => (x.id === m.id ? u : x)));
      setDrafts((p) => ({ ...p, [m.id]: stripId(u) }));
    } finally {
      setBusy(null);
    }
  }
  async function remove(m: PaymentMethod) {
    if (!confirm(`روش «${m.title}» حذف شود؟`)) return;
    setBusy(m.id);
    try {
      await api.paymentMethods.remove(m.id);
      setMethods((p) => p.filter((x) => x.id !== m.id));
    } finally {
      setBusy(null);
    }
  }
  async function add() {
    setAdding(true);
    try {
      const created = await api.paymentMethods.create({
        type: "Card",
        title: "روش جدید",
        holder: "",
        value: "",
        network: "",
        sheba: "",
        accountNumber: "",
        instructions: "",
        feePercent: 0,
        isActive: true,
        sortOrder: methods.length + 1,
      });
      setMethods((p) => [...p, created]);
      setDrafts((p) => ({ ...p, [created.id]: stripId(created) }));
    } finally {
      setAdding(false);
    }
  }

  return (
    <div>
      <PageHeader
        title="روش‌های پرداخت"
        desc="کارت بانکی، کیف پول ارز دیجیتال و درگاه‌های پرداخت"
        action={
          <button onClick={add} disabled={adding} className="flex items-center gap-2 rounded-xl bg-gradient-to-l from-[#e60053] to-[#9c0038] px-5 py-2.5 text-sm font-bold text-white transition hover:brightness-110">
            {adding ? <Spinner /> : <AdminIcon name="plus" className="h-4 w-4" />}
            روش جدید
          </button>
        }
      />

      {loading ? (
        <div className="grid place-items-center py-24"><Spinner className="h-8 w-8" /></div>
      ) : error ? (
        <Card className="p-8 text-center text-rose-400">{error}</Card>
      ) : (
        <div className="space-y-6">
          <div className="grid gap-5 lg:grid-cols-2">
            {methods.map((m) => {
              const d = drafts[m.id];
              if (!d) return null;
              return (
                <Card key={m.id} className="p-5">
                  <div className="mb-4 flex items-center justify-between">
                    <span className="rounded-lg bg-[#3a64f2]/15 px-3 py-1 text-xs font-bold text-[#6f93ff]">{typeLabels[d.type]}</span>
                    <label className="flex items-center gap-2 text-xs text-white/60">
                      نمایش
                      <Toggle checked={d.isActive} onChange={(v) => setField(m.id, "isActive", v)} />
                    </label>
                  </div>
                  <div className="grid gap-3">
                    <div className="grid grid-cols-2 gap-3">
                      <Field label="نوع">
                        <select value={d.type} onChange={(e) => setField(m.id, "type", e.target.value as PaymentType)} className={`${inputCls} h-10`}>
                          {typeOptions.map((t) => <option key={t} value={t} className="bg-[#15151f]">{typeLabels[t]}</option>)}
                        </select>
                      </Field>
                      <Field label="عنوان">
                        <input value={d.title} onChange={(e) => setField(m.id, "title", e.target.value)} className={`${inputCls} h-10`} />
                      </Field>
                      <Field label="صاحب حساب / برچسب">
                        <input value={d.holder} onChange={(e) => setField(m.id, "holder", e.target.value)} className={`${inputCls} h-10`} />
                      </Field>
                      <Field label={networkLabel[d.type]}>
                        <input value={d.network} onChange={(e) => setField(m.id, "network", e.target.value)} className={`${inputCls} h-10`} />
                      </Field>
                    </div>
                    <Field label={valueLabel[d.type]}>
                      <input value={d.value} onChange={(e) => setField(m.id, "value", e.target.value)} dir="ltr" className={`${inputCls} h-10 text-left`} />
                    </Field>
                    {d.type === "Card" && (
                      <div className="grid grid-cols-2 gap-3">
                        <Field label="شماره شبا (اختیاری)">
                          <input value={d.sheba} onChange={(e) => setField(m.id, "sheba", e.target.value)} dir="ltr" placeholder="IR..." className={`${inputCls} h-10 text-left`} />
                        </Field>
                        <Field label="شماره حساب (اختیاری)">
                          <input value={d.accountNumber} onChange={(e) => setField(m.id, "accountNumber", e.target.value)} dir="ltr" className={`${inputCls} h-10 text-left`} />
                        </Field>
                      </div>
                    )}
                    <Field label="راهنمای پرداخت">
                      <textarea rows={2} value={d.instructions} onChange={(e) => setField(m.id, "instructions", e.target.value)} className={`${inputCls} h-auto py-2.5`} />
                    </Field>
                    <Field label="کارمزد / مالیات (٪)">
                      <input type="number" dir="ltr" min={0} value={d.feePercent} onChange={(e) => setField(m.id, "feePercent", Math.max(0, Number(e.target.value)))} className={`${inputCls} h-10 text-left`} />
                    </Field>
                    <div className="flex items-center gap-2">
                      <button
                        onClick={() => save(m)}
                        disabled={!dirty(m) || busy === m.id}
                        className={`grid h-10 flex-1 place-items-center rounded-xl text-sm font-bold transition ${dirty(m) ? "bg-gradient-to-l from-[#1733d6] to-[#3a64f2] text-white hover:brightness-110" : "cursor-default border border-white/10 text-white/30"}`}
                      >
                        {busy === m.id ? <Spinner /> : "ذخیره"}
                      </button>
                      <button onClick={() => remove(m)} className="grid h-10 w-10 place-items-center rounded-xl border border-white/10 text-white/55 transition hover:border-rose-500/50 hover:text-rose-400">
                        <AdminIcon name="trash" className="h-4 w-4" />
                      </button>
                    </div>
                  </div>
                </Card>
              );
            })}
          </div>

          {settings && <PaymentSettingsCard settings={settings} setSettings={setSettings} />}
          <ResidCard methods={methods} />
        </div>
      )}
    </div>
  );
}

function PaymentSettingsCard({ settings, setSettings }: { settings: PaymentSettings; setSettings: (s: PaymentSettings) => void }) {
  const [draft, setDraft] = useState<PaymentSettings>(settings);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  // Write-only: the token is never sent back to the browser, so an empty box means "keep the stored one".
  const [botToken, setBotToken] = useState("");

  const set = <K extends keyof PaymentSettings>(key: K, value: PaymentSettings[K]) => setDraft((p) => ({ ...p, [key]: value }));

  async function save() {
    setSaving(true);
    setSaved(false);
    try {
      const u = await api.paymentSettings.update({ ...draft, telegramBotToken: botToken || undefined });
      setSettings(u);
      setDraft(u);
      setBotToken("");
      setSaved(true);
    } finally {
      setSaving(false);
    }
  }

  return (
    <Card className="p-6">
      <h3 className="mb-1 text-lg font-bold text-white">اتصال تلگرام و تأیید پرداخت</h3>
      <p className="mb-5 text-sm text-white/45">رسیدها به ربات تلگرام ارسال و تأیید دستی از سایت یا تلگرام انجام می‌شود.</p>

      <label className="flex cursor-pointer items-center justify-between rounded-xl bg-white/[0.03] px-4 py-3">
        <span className="text-sm text-white/80">فعال‌سازی ربات تلگرام</span>
        <Toggle checked={draft.telegramEnabled} onChange={(v) => set("telegramEnabled", v)} />
      </label>

      <div className="mt-4 grid gap-4 sm:grid-cols-2">
        <Field label="توکن ربات (Bot Token)">
          <input
            type="password"
            value={botToken}
            onChange={(e) => setBotToken(e.target.value)}
            dir="ltr"
            className={`${inputCls} text-left`}
            placeholder={draft.hasTelegramBotToken ? "ذخیره‌شده — خالی بگذارید تا تغییر نکند" : "123456:ABC-DEF..."}
          />
        </Field>
        <Field label="شناسه چت ادمین (Chat ID)">
          <input value={draft.telegramChatId} onChange={(e) => set("telegramChatId", e.target.value)} dir="ltr" className={`${inputCls} text-left`} placeholder="-1001234567890" />
        </Field>
      </div>

      <div className="mt-4 grid gap-4 sm:grid-cols-2">
        <label className="flex cursor-pointer items-center justify-between rounded-xl bg-white/[0.03] px-4 py-3">
          <span className="text-sm text-white/80">الزام ارسال رسید</span>
          <Toggle checked={draft.requireReceipt} onChange={(v) => set("requireReceipt", v)} />
        </label>
        <Field label="تأیید خودکار زیر مبلغ (۰ = غیرفعال)">
          <input type="number" dir="ltr" value={draft.autoApproveUnder} onChange={(e) => set("autoApproveUnder", Number(e.target.value))} className={`${inputCls} text-left`} />
        </Field>
      </div>
      {draft.autoApproveUnder > 0 && (
        <p className="mt-2 text-xs text-white/45">تراکنش‌های زیر {formatToman(draft.autoApproveUnder)} به‌صورت خودکار تأیید می‌شوند.</p>
      )}

      <div className="mt-6 flex items-center gap-3">
        <button onClick={save} disabled={saving} className="flex h-11 items-center gap-2 rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] px-8 text-sm font-bold text-white transition hover:brightness-110">
          {saving ? <Spinner /> : "ذخیره تنظیمات"}
        </button>
        {saved && <span className="text-sm font-medium text-emerald-400">✓ ذخیره شد</span>}
      </div>
    </Card>
  );
}

// The automatic card-to-card gateway. Owner-only on the server, so for anyone else this simply does not
// appear rather than showing a card that refuses to load.
function ResidCard({ methods }: { methods: PaymentMethod[] }) {
  const [draft, setDraft] = useState<ResidSettings | null>(null);
  const [apiSecret, setApiSecret] = useState("");
  const [webhookSecret, setWebhookSecret] = useState("");
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [denied, setDenied] = useState(false);
  const [check, setCheck] = useState<{ ok: boolean; error: string | null } | null>(null);
  const [checking, setChecking] = useState(false);

  useEffect(() => {
    api.resid.settings().then(setDraft).catch(() => setDenied(true));
  }, []);

  if (denied) return null;
  if (!draft) return <Card className="p-6"><Spinner /></Card>;

  const set = <K extends keyof ResidSettings>(key: K, value: ResidSettings[K]) =>
    setDraft((p) => (p ? { ...p, [key]: value } : p));

  async function save() {
    if (!draft) return;
    setSaving(true);
    setSaved(false);
    try {
      const u = await api.resid.saveSettings({
        enabled: draft.enabled,
        baseUrl: draft.baseUrl,
        apiId: draft.apiId,
        paymentMethodId: draft.paymentMethodId,
        forOrders: draft.forOrders,
        forWallet: draft.forWallet,
        ttlSeconds: draft.ttlSeconds,
        maxAutoAmount: draft.maxAutoAmount,
        apiSecret: apiSecret || undefined,
        webhookSecret: webhookSecret || undefined,
      });
      setDraft(u);
      setApiSecret("");
      setWebhookSecret("");
      setSaved(true);
    } catch (e) {
      alert(e instanceof Error ? e.message : "ذخیره نشد");
    } finally {
      setSaving(false);
    }
  }

  async function runCheck() {
    setChecking(true);
    setCheck(null);
    try {
      setCheck(await api.resid.check());
    } finally {
      setChecking(false);
    }
  }

  return (
    <Card className="p-6">
      <h3 className="mb-1 text-lg font-bold text-white">درگاه پرداخت خودکار (رسید)</h3>
      <p className="mb-5 text-sm text-white/45">
        مبلغ یکتا برای هر پرداخت رزرو می‌شود و با رسیدن پیامک بانک، پرداخت خودکار تأیید می‌شود. روش کارت‌به‌کارت دستی دست‌نخورده باقی می‌ماند.
      </p>

      <label className="flex cursor-pointer items-center justify-between rounded-xl bg-white/[0.03] px-4 py-3">
        <span className="text-sm text-white/80">فعال‌سازی درگاه</span>
        <Toggle checked={draft.enabled} onChange={(v) => set("enabled", v)} />
      </label>

      <div className="mt-4 grid gap-4 sm:grid-cols-2">
        <Field label="آدرس درگاه">
          <input value={draft.baseUrl} onChange={(e) => set("baseUrl", e.target.value)} dir="ltr" className={`${inputCls} text-left`} placeholder="https://pay.example.ir" />
        </Field>
        <Field label="شناسه API (X-Api-Id)">
          <input value={draft.apiId} onChange={(e) => set("apiId", e.target.value)} dir="ltr" className={`${inputCls} text-left`} placeholder="api_..." />
        </Field>
        <Field label="کلید API (X-Api-Secret)">
          <input
            type="password"
            value={apiSecret}
            onChange={(e) => setApiSecret(e.target.value)}
            dir="ltr"
            className={`${inputCls} text-left`}
            placeholder={draft.hasApiSecret ? "ذخیره‌شده — خالی بگذارید تا تغییر نکند" : "sk_..."}
          />
        </Field>
        <Field label="کلید وب‌هوک (Webhook Secret)">
          <input
            type="password"
            value={webhookSecret}
            onChange={(e) => setWebhookSecret(e.target.value)}
            dir="ltr"
            className={`${inputCls} text-left`}
            placeholder={draft.hasWebhookSecret ? "ذخیره‌شده — خالی بگذارید تا تغییر نکند" : "whsec_..."}
          />
        </Field>
      </div>

      <Field label="نشانی وب‌هوک — این را در پنل رسید ثبت کنید">
        <input value={draft.webhookUrl} readOnly dir="ltr" className={`${inputCls} text-left text-white/60`} />
      </Field>

      <div className="mt-4 grid gap-4 sm:grid-cols-2">
        <Field label="روش پرداخت متصل به این درگاه">
          <select value={draft.paymentMethodId} onChange={(e) => set("paymentMethodId", Number(e.target.value))} className={`${inputCls} h-10`}>
            <option value={0} className="bg-[#15151f]">انتخاب نشده</option>
            {methods.map((m) => (
              <option key={m.id} value={m.id} className="bg-[#15151f]">{m.title}</option>
            ))}
          </select>
        </Field>
        <Field label="مهلت پرداخت (ثانیه — بین ۶۰ تا ۳۶۰۰)">
          <input type="number" dir="ltr" min={60} max={3600} value={draft.ttlSeconds} onChange={(e) => set("ttlSeconds", Number(e.target.value))} className={`${inputCls} text-left`} />
        </Field>
      </div>

      <div className="mt-4 grid gap-4 sm:grid-cols-2">
        <label className="flex cursor-pointer items-center justify-between rounded-xl bg-white/[0.03] px-4 py-3">
          <span className="text-sm text-white/80">پرداخت سفارش</span>
          <Toggle checked={draft.forOrders} onChange={(v) => set("forOrders", v)} />
        </label>
        <label className="flex cursor-pointer items-center justify-between rounded-xl bg-white/[0.03] px-4 py-3">
          <span className="text-sm text-white/80">شارژ کیف پول</span>
          <Toggle checked={draft.forWallet} onChange={(v) => set("forWallet", v)} />
        </label>
      </div>

      <div className="mt-4">
        <Field label="سقف پرداخت خودکار (۰ = بدون سقف)">
          <input type="number" dir="ltr" min={0} value={draft.maxAutoAmount} onChange={(e) => set("maxAutoAmount", Math.max(0, Number(e.target.value)))} className={`${inputCls} text-left`} />
        </Field>
        {draft.maxAutoAmount > 0 && (
          <p className="mt-2 text-xs text-white/45">پرداخت‌های بالاتر از {formatToman(draft.maxAutoAmount)} از این درگاه عبور نمی‌کنند و مسیر دستی می‌مانند.</p>
        )}
      </div>

      <div className="mt-6 flex flex-wrap items-center gap-3">
        <button onClick={save} disabled={saving} className="flex h-11 items-center gap-2 rounded-xl bg-gradient-to-l from-[#1733d6] to-[#3a64f2] px-8 text-sm font-bold text-white transition hover:brightness-110">
          {saving ? <Spinner /> : "ذخیره تنظیمات درگاه"}
        </button>
        <button onClick={runCheck} disabled={checking} className="flex h-11 items-center gap-2 rounded-xl border border-white/10 px-6 text-sm font-bold text-white/75 transition hover:border-white/25">
          {checking ? <Spinner /> : "تست اتصال"}
        </button>
        {saved && <span className="text-sm font-medium text-emerald-400">✓ ذخیره شد</span>}
        {check && (
          <span className={`text-sm font-medium ${check.ok ? "text-emerald-400" : "text-rose-400"}`}>
            {check.ok ? "✓ اتصال برقرار است" : check.error}
          </span>
        )}
      </div>
    </Card>
  );
}

function stripId<T extends { id: number }>(item: T): Omit<T, "id"> {
  const { id, ...rest } = item;
  void id;
  return rest;
}
