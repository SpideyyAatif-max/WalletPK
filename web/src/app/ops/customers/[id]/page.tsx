"use client";

import { useMutation, useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, Lock, ShieldAlert, Unlock, Workflow } from "lucide-react";
import Link from "next/link";
import { useParams } from "next/navigation";
import { useState, type ReactNode } from "react";
import { SeverityBadge, StateBadge, When } from "@/components/ops/ui";
import { TransactionList } from "@/components/transaction-list";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { customerApi, customerKeys, deviceState, linesOf, usedPercent, walletNames, type LimitUsage } from "@/lib/customers";
import { formatDay } from "@/lib/dates";
import { formatMoney, formatPaisa } from "@/lib/money";
import { opsApi, opsKeys, sagaServices } from "@/lib/ops";
import { formatLocal } from "@/lib/phone";
import { isCompliance } from "@/lib/roles";
import { useSession } from "@/lib/session";
import type { StatementLine } from "@/lib/types";
import { useNow } from "@/lib/use-now";
import { cn } from "@/lib/utils";

/**
 * Customer 360 (M14.C5): one customer as every service knows them. Identity (profile, CNIC, phones, limits),
 * the Ledger (wallets, statement), the Saga services (payments), Fraud (compliance only) and Notifications.
 * Each part loads on its own, so one slow service does not hold up the rest.
 */
export default function CustomerPage() {
  const { id } = useParams<{ id: string }>();
  const { user } = useSession();
  const compliance = isCompliance(user);
  const now = useNow(30_000);
  const queryClient = useQueryClient();

  const profile = useQuery({ queryKey: customerKeys.profile(id), queryFn: () => customerApi.profile(id) });
  const money = useQuery({ queryKey: customerKeys.money(id), queryFn: () => customerApi.money(id), refetchInterval: 15_000 });
  const notifications = useQuery({ queryKey: customerKeys.notifications(id), queryFn: () => customerApi.notifications(id) });
  const fraud = useQuery({ queryKey: opsKeys.account(id), queryFn: () => opsApi.account(id), enabled: compliance });
  const sagas = useQueries({
    queries: sagaServices.map((service) => ({
      queryKey: opsKeys.sagas(service.id, { userId: id, limit: 5 }),
      queryFn: () => opsApi.sagas(service.id, { userId: id, limit: 5 }),
    })),
  });

  const [older, setOlder] = useState<StatementLine[]>([]);
  const [olderCursor, setOlderCursor] = useState<number | null | undefined>(undefined);
  const more = useMutation({
    mutationFn: (before: number) => customerApi.transactions(id, before),
    onSuccess: (page) => {
      setOlder((current) => [...current, ...page.items]);
      setOlderCursor(page.nextBefore);
    },
  });

  const [reason, setReason] = useState("");
  const freeze = useMutation({
    mutationFn: (frozen: boolean) => (frozen ? opsApi.unfreeze(id, reason) : opsApi.freeze(id, reason)),
    onSuccess: () => {
      setReason("");
      void queryClient.invalidateQueries({ queryKey: opsKeys.account(id) });
      void queryClient.invalidateQueries({ queryKey: customerKeys.profile(id) });
    },
  });

  if (profile.error) {
    return (
      <div className="space-y-4">
        <BackLink />
        <Alert>{profile.error.message}</Alert>
      </div>
    );
  }

  const person = profile.data;
  const lines = [...linesOf(money.data?.transactions), ...older];
  const nextBefore = olderCursor === undefined ? money.data?.transactions?.nextBefore : olderCursor;
  const payments = sagas
    .flatMap((query, index) => (query.data ?? []).map((saga) => ({ ...saga, service: sagaServices[index]!.id, serviceName: sagaServices[index]!.name })))
    .sort((left, right) => right.createdAt.localeCompare(left.createdAt))
    .slice(0, 10);
  const frozen = fraud.data?.frozen ?? person?.status === "Frozen";

  return (
    <div className="space-y-6">
      <BackLink />

      <Card className="flex flex-wrap items-start justify-between gap-4 p-5">
        <div className="space-y-1">
          <h1 className="text-2xl font-bold text-ink-900">{person?.kyc?.fullName ?? (person ? formatLocal(person.phoneNumber) : "Loading…")}</h1>
          {person && (
            <>
              <p className="text-sm text-ink-600">
                {formatLocal(person.phoneNumber)} · {person.kycTier} · {person.role} · joined {formatDay(person.createdAt)}
                {person.lastLoginAt && <> · last login <When at={person.lastLoginAt} /></>}
              </p>
              <div className="flex flex-wrap gap-2 pt-1">
                <Pill tone={person.status === "Active" ? "good" : "bad"}>{person.status}</Pill>
                {frozen && person.status !== "Frozen" && <Pill tone="bad">Wallet frozen</Pill>}
                {person.lockedUntil && (
                  <Pill tone="warn">
                    Locked until <When at={person.lockedUntil} />
                  </Pill>
                )}
                {person.failedMpinAttempts > 0 && <Pill tone="warn">{person.failedMpinAttempts} wrong MPIN{person.failedMpinAttempts === 1 ? "" : "s"}</Pill>}
              </div>
              <p className="font-mono text-xs text-ink-400">{person.userId}</p>
            </>
          )}
        </div>
        <div className="flex flex-col items-end gap-2">
          <Link
            href={`/ops/sagas?userId=${id}`}
            className="inline-flex h-9 items-center gap-1.5 rounded-xl border border-ink-200 bg-white px-3 text-sm font-semibold text-ink-800 hover:bg-ink-50"
          >
            <Workflow className="h-4 w-4" aria-hidden /> All their payments
          </Link>
          {compliance && fraud.data && (
            <form
              className="flex items-center gap-2"
              onSubmit={(event) => {
                event.preventDefault();
                freeze.mutate(fraud.data!.frozen);
              }}
            >
              <Input value={reason} onChange={(event) => setReason(event.target.value)} placeholder="Reason (kept in the audit log)" aria-label="Reason" className="h-9 w-64" />
              <Button type="submit" size="sm" variant={fraud.data.frozen ? "outline" : "danger"} disabled={reason.trim().length < 5} loading={freeze.isPending}>
                {fraud.data.frozen ? <Unlock className="h-4 w-4" aria-hidden /> : <Lock className="h-4 w-4" aria-hidden />} {fraud.data.frozen ? "Unfreeze" : "Freeze"}
              </Button>
            </form>
          )}
        </div>
      </Card>
      {freeze.error && <Alert>{freeze.error.message}</Alert>}

      <div className="grid gap-6 xl:grid-cols-3">
        <Section title="Wallets" error={money.error}>
          {money.data && money.data.wallets.length === 0 && <p className="text-sm text-ink-500">No wallet opened.</p>}
          <ul className="space-y-3">
            {money.data?.wallets.map((wallet) => (
              <li key={wallet.walletId} className="rounded-xl bg-ink-50 p-3">
                <div className="flex items-baseline justify-between">
                  <span className="text-sm font-medium">{walletNames[wallet.type] ?? wallet.type}</span>
                  <span className={cn("text-xs font-semibold", wallet.status === "Active" ? "text-ink-500" : "text-red-700")}>{wallet.status}</span>
                </div>
                <p className="tabular mt-1 text-2xl font-bold">{formatMoney(wallet.available)}</p>
                <p className="text-xs text-ink-500">
                  available · {formatMoney(wallet.balance)} balance{wallet.held.minorUnits > 0 && `, ${formatMoney(wallet.held)} held`}
                  {wallet.walletNumber && ` · ${wallet.walletNumber}`}
                </p>
              </li>
            ))}
          </ul>
        </Section>

        <Section title="Limits" error={profile.error}>
          {person?.limits ? (
            <div className="space-y-3 text-sm">
              <Usage label="Today" usage={person.limits.daily} />
              <Usage label="This month" usage={person.limits.monthly} />
              <p className="text-ink-600">
                Up to {formatMoney(person.limits.perTransaction)} a payment; balance up to {formatMoney(person.limits.maxBalance)} ({person.limits.kycTier}).
              </p>
              {person.limits.coolingOffUntil && Date.parse(person.limits.coolingOffUntil) > now && (
                <p className="text-amber-700">
                  New-phone cooling-off until <When at={person.limits.coolingOffUntil} />: lower limits for that phone.
                </p>
              )}
            </div>
          ) : (
            <p className="text-sm text-ink-500">{person ? "Limits could not be read." : "…"}</p>
          )}
        </Section>

        <Section title="Identity">
          {person?.kyc ? (
            <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5 text-sm">
              <dt className="text-ink-500">Name</dt>
              <dd className="font-medium">{person.kyc.fullName}</dd>
              <dt className="text-ink-500">CNIC</dt>
              <dd className="tabular">{person.kyc.cnicMasked}</dd>
              <dt className="text-ink-500">Born</dt>
              <dd>{person.kyc.dateOfBirth}</dd>
              <dt className="text-ink-500">Verified</dt>
              <dd>
                <When at={person.kyc.verifiedAt} /> <span className="text-xs text-ink-400">({person.kyc.reference})</span>
              </dd>
            </dl>
          ) : (
            <p className="text-sm text-ink-500">{person ? "No CNIC verified (L0)." : "…"}</p>
          )}
        </Section>
      </div>

      <div className="grid gap-6 xl:grid-cols-5">
        <Section title="Phones" className="xl:col-span-2">
          <ul className="divide-y divide-ink-100">
            {person?.devices.map((device) => {
              const state = deviceState(device, now);
              return (
                <li key={device.deviceId} className="flex items-start justify-between gap-3 py-2.5">
                  <div className="min-w-0">
                    <p className="text-sm font-medium">{device.name}</p>
                    <p className="text-xs text-ink-500">
                      Added <When at={device.trustedAt} /> · last seen <When at={device.lastSeenAt} />
                      {device.simChangedAt && (
                        <>
                          {" "}
                          · SIM changed <When at={device.simChangedAt} />
                        </>
                      )}
                    </p>
                    {state.detail && <p className="text-xs text-ink-500">{state.detail}</p>}
                  </div>
                  <Pill tone={state.tone}>{state.label}</Pill>
                </li>
              );
            })}
          </ul>
          {person?.devices.length === 0 && <p className="text-sm text-ink-500">No phone yet.</p>}
        </Section>

        <Section title="Payments" className="xl:col-span-3" error={sagas.find((query) => query.error)?.error}>
          {payments.length === 0 ? (
            <p className="text-sm text-ink-500">{sagas.some((query) => query.isLoading) ? "…" : "No payments that needed a Saga (bank, bills, top-ups, QR, agents)."}</p>
          ) : (
            <ul className="divide-y divide-ink-100">
              {payments.map((saga) => (
                <li key={saga.id}>
                  <Link href={`/ops/sagas?service=${saga.service}&userId=${id}&open=${saga.id}`} className="flex items-center justify-between gap-3 py-2 hover:bg-ink-50">
                    <span className="min-w-0 text-sm">
                      <span className="font-medium">{saga.type}</span> <span className="text-xs text-ink-400">{saga.serviceName}</span>
                      <span className="block text-xs text-ink-500">
                        <When at={saga.createdAt} />
                        {saga.wakeReason && ` · ${saga.wakeReason}`}
                      </span>
                    </span>
                    <StateBadge state={saga.state} completed={saga.isCompleted} />
                  </Link>
                </li>
              ))}
            </ul>
          )}
        </Section>
      </div>

      <div className="grid gap-6 xl:grid-cols-5">
        <Section title="Statement" className="xl:col-span-3" error={money.error}>
          {lines.length === 0 ? (
            <p className="text-sm text-ink-500">{money.isLoading ? "…" : "No entries yet."}</p>
          ) : (
            <TransactionList lines={lines} />
          )}
          {nextBefore ? (
            <Button variant="outline" size="sm" onClick={() => more.mutate(nextBefore)} loading={more.isPending} className="mt-2">
              Load older
            </Button>
          ) : null}
        </Section>

        <Section title="Fraud" className="xl:col-span-2" error={fraud.error}>
          {!compliance ? (
            <p className="flex items-center gap-2 text-sm text-ink-500">
              <ShieldAlert className="h-4 w-4" aria-hidden /> Fraud alerts and freezes are for compliance officers and admins.
            </p>
          ) : fraud.data ? (
            <div className="space-y-3">
              <p className={cn("text-sm font-medium", fraud.data.frozen ? "text-red-700" : "text-brand-700")}>
                {fraud.data.frozen ? `Frozen: ${fraud.data.reason ?? "no reason given"}` : "Not frozen"}
                {fraud.data.changedAt && (
                  <span className="font-normal text-ink-500">
                    {" "}
                    · <When at={fraud.data.changedAt} /> by {fraud.data.changedBy}
                  </span>
                )}
              </p>
              {fraud.data.alerts.length === 0 ? (
                <p className="text-sm text-ink-500">No alerts.</p>
              ) : (
                <ul className="divide-y divide-ink-100">
                  {fraud.data.alerts.slice(0, 6).map((alert) => (
                    <li key={alert.id} className="flex items-start gap-2 py-2">
                      <SeverityBadge severity={alert.severity} />
                      <div className="min-w-0 text-sm">
                        <p>{alert.summary}</p>
                        <p className="text-xs text-ink-500">
                          <When at={alert.createdAt} /> · score {alert.score} · {alert.action}
                          {alert.amountPaisa !== null && ` · ${formatPaisa(alert.amountPaisa)}`}
                        </p>
                      </div>
                    </li>
                  ))}
                </ul>
              )}
              <Link href={`/ops/fraud?userId=${id}`} className="text-sm font-medium text-brand-700 hover:underline">
                All their alerts
              </Link>
            </div>
          ) : (
            <p className="text-sm text-ink-500">…</p>
          )}
        </Section>
      </div>

      <Section title="What they were told" error={notifications.error}>
        {notifications.data && (
          <div className="grid gap-6 xl:grid-cols-2">
            <div>
              <p className="mb-2 text-xs font-semibold tracking-wide text-ink-500 uppercase">
                In the app · {notifications.data.unreadCount} unread
                {notifications.data.settings && ` · reads in ${notifications.data.settings.language === "ur" ? "Urdu" : "English"}`}
              </p>
              {notifications.data.notifications.length === 0 ? (
                <p className="text-sm text-ink-500">Nothing yet.</p>
              ) : (
                <ul className="space-y-2">
                  {notifications.data.notifications.map((item) => (
                    <li key={item.id} className="text-sm">
                      <p className={cn("font-medium", !item.read && "text-ink-900")}>
                        {!item.read && <span className="mr-1.5 inline-block h-2 w-2 rounded-full bg-brand-500" aria-label="Unread" />}
                        {item.title}
                      </p>
                      <p className="text-ink-600">{item.body}</p>
                      <p className="text-xs text-ink-400">
                        <When at={item.createdAt} />
                      </p>
                    </li>
                  ))}
                </ul>
              )}
            </div>
            <div>
              <p className="mb-2 text-xs font-semibold tracking-wide text-ink-500 uppercase">
                Texts and emails
                {notifications.data.settings && ` · SMS ${notifications.data.settings.smsEnabled ? "on" : "off"}, email ${notifications.data.settings.emailEnabled ? "on" : "off"}`}
              </p>
              {notifications.data.deliveries.length === 0 ? (
                <p className="text-sm text-ink-500">None sent.</p>
              ) : (
                <ul className="divide-y divide-ink-100 text-sm">
                  {notifications.data.deliveries.map((delivery) => (
                    <li key={delivery.id} className="flex items-start justify-between gap-3 py-2">
                      <div className="min-w-0">
                        <p>
                          <span className="font-medium">{delivery.channel}</span> · {delivery.template}
                        </p>
                        <p className="truncate text-xs text-ink-500">
                          to {delivery.to} · <When at={delivery.createdAt} />
                          {delivery.attempts > 1 && ` · ${delivery.attempts} tries`}
                        </p>
                        {delivery.lastError && <p className="text-xs text-red-700">{delivery.lastError}</p>}
                      </div>
                      <Pill tone={delivery.status === "Sent" ? "good" : delivery.status === "Failed" ? "bad" : "warn"}>{delivery.status}</Pill>
                    </li>
                  ))}
                </ul>
              )}
            </div>
          </div>
        )}
      </Section>
    </div>
  );
}

function Section({ title, children, className, error }: { title: string; children: ReactNode; className?: string; error?: Error | null }) {
  return (
    <Card className={cn("space-y-3 p-4", className)}>
      <h2 className="font-semibold">{title}</h2>
      {error ? <Alert>{error.message}</Alert> : children}
    </Card>
  );
}

function Pill({ tone, children }: { tone: "good" | "warn" | "bad" | "neutral"; children: ReactNode }) {
  const tones = {
    good: "bg-brand-50 text-brand-800 ring-brand-200",
    warn: "bg-amber-50 text-amber-800 ring-amber-200",
    bad: "bg-red-50 text-red-800 ring-red-200",
    neutral: "bg-ink-100 text-ink-700 ring-ink-200",
  };
  return <span className={cn("inline-flex shrink-0 items-center gap-1 rounded-full px-2 py-0.5 text-xs font-medium ring-1 ring-inset", tones[tone])}>{children}</span>;
}

function Usage({ label, usage }: { label: string; usage: LimitUsage }) {
  const percent = usedPercent(usage);
  return (
    <div>
      <div className="flex justify-between">
        <span>{label}</span>
        <span className="tabular text-ink-600">
          {formatMoney(usage.used)} of {formatMoney(usage.limit)}
        </span>
      </div>
      <div className="mt-1 h-2 rounded-full bg-ink-100">
        <div className={cn("h-2 rounded-full", percent >= 90 ? "bg-red-500" : percent >= 70 ? "bg-amber-500" : "bg-brand-500")} style={{ width: `${Math.max(percent, 1)}%` }} />
      </div>
    </div>
  );
}

function BackLink() {
  return (
    <Link href="/ops/customers" className="inline-flex items-center gap-1 text-sm font-medium text-brand-700 hover:underline">
      <ArrowLeft className="h-4 w-4" aria-hidden /> Customers
    </Link>
  );
}
