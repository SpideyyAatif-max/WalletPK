"use client";

import { CheckCircle2, CircleDashed, XCircle } from "lucide-react";
import { Table } from "@/components/ops/ui";
import { actionNames, offset, runTone, type ActionSummary, type Check, type InvariantCheck, type RunEvent } from "@/lib/simulation";
import { cn } from "@/lib/utils";

const tones = {
  good: "bg-brand-50 text-brand-800 ring-brand-200",
  bad: "bg-red-50 text-red-800 ring-red-200",
  warn: "bg-amber-50 text-amber-800 ring-amber-200",
  neutral: "bg-ink-100 text-ink-700 ring-ink-200",
  live: "bg-sky-50 text-sky-800 ring-sky-200",
};

export function RunStatus({ status, className }: { status: string; className?: string }) {
  const { label, tone } = runTone(status);
  return (
    <span className={cn("inline-flex items-center gap-1 rounded-full px-2 py-0.5 text-xs font-medium ring-1 ring-inset", tones[tone], className)}>
      {tone === "live" && <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-sky-500" aria-hidden />}
      {label}
    </span>
  );
}

export function Progress({ value, className }: { value: number; className?: string }) {
  return (
    <div className={cn("h-2 rounded-full bg-ink-100", className)} role="progressbar" aria-valuenow={value} aria-valuemin={0} aria-valuemax={100}>
      <div className="h-2 rounded-full bg-brand-500 transition-[width] duration-700" style={{ width: `${Math.min(Math.max(value, 0), 100)}%` }} />
    </div>
  );
}

/** A run's checks: what should be true, what was measured. */
export function Checks({ checks, running }: { checks: Check[]; running?: boolean }) {
  if (checks.length === 0) {
    return <p className="text-sm text-ink-500">{running ? "The checks are made as the run goes and at the end." : "This run has no checks (a traffic session)."}</p>;
  }

  return (
    <ul className="divide-y divide-ink-100">
      {checks.map((check) => (
        <li key={check.name} className="flex items-start gap-3 py-2">
          {check.passed ? <CheckCircle2 className="mt-0.5 h-4 w-4 shrink-0 text-brand-600" aria-label="Held" /> : <XCircle className="mt-0.5 h-4 w-4 shrink-0 text-red-600" aria-label="Broken" />}
          <div className="min-w-0 flex-1">
            <p className="text-sm font-medium">{check.name}</p>
            <p className="text-xs text-ink-500">
              Expected {check.expected} · got <span className={cn("font-medium", check.passed ? "text-ink-700" : "text-red-700")}>{check.actual}</span>
            </p>
          </div>
        </li>
      ))}
    </ul>
  );
}

/** Per-action counts and latencies. */
export function ActionsTable({ actions }: { actions: ActionSummary[] }) {
  return (
    <Table head={["Action", "Total", "Accepted", "Declined", "Throttled", "Failed", "Skipped", "p50 ms", "p95 ms", "p99 ms"]} empty={actions.length === 0 && "No actions yet."}>
      {actions.map((action) => (
        <tr key={action.action} className="tabular">
          <td className="px-4 py-2">
            <span className="font-medium">{actionNames[action.action] ?? action.action}</span>
            {actionNames[action.action] && <span className="ml-1 text-xs text-ink-400">{action.action}</span>}
          </td>
          <td className="px-4 py-2">{action.total.toLocaleString("en-PK")}</td>
          <td className="px-4 py-2">{action.succeeded.toLocaleString("en-PK")}</td>
          <td className="px-4 py-2">{action.declined.toLocaleString("en-PK")}</td>
          <td className={cn("px-4 py-2", action.throttled > 0 && "text-amber-700")}>{action.throttled.toLocaleString("en-PK")}</td>
          <td className={cn("px-4 py-2", action.failed > 0 && "font-semibold text-red-700")}>{action.failed.toLocaleString("en-PK")}</td>
          <td className={cn("px-4 py-2", action.skipped > 0 ? "text-amber-700" : "text-ink-400")}>{action.skipped.toLocaleString("en-PK")}</td>
          <td className="px-4 py-2">{action.p50Ms}</td>
          <td className="px-4 py-2">{action.p95Ms}</td>
          <td className="px-4 py-2">{action.p99Ms}</td>
        </tr>
      ))}
    </Table>
  );
}

/** What happened during a run: stages, chaos switched on and off, warnings. */
export function Events({ events, startedAt, limit, running = true }: { events: RunEvent[]; startedAt: string; limit?: number; running?: boolean }) {
  const shown = limit ? events.slice(-limit) : events;
  if (shown.length === 0) return <p className="text-sm text-ink-500">{running ? "Nothing yet." : "Nothing was recorded."}</p>;
  return (
    <ol className="space-y-1.5 text-sm">
      {shown.map((event, index) => (
        <li key={`${event.at}-${index}`} className="flex gap-3">
          <span className="tabular w-12 shrink-0 text-xs leading-5 text-ink-400">{offset(startedAt, event.at)}</span>
          <span
            className={cn(
              "w-14 shrink-0 text-xs leading-5 font-semibold uppercase",
              event.kind === "chaos" ? "text-amber-700" : event.kind === "warning" ? "text-red-700" : "text-ink-400",
            )}
          >
            {event.kind}
          </span>
          <span className="min-w-0 flex-1">{event.text}</span>
        </li>
      ))}
    </ol>
  );
}

const invariantLabels: Record<string, string> = {
  debits_equal_credits: "Debits = credits",
  trial_balance_zero: "Trial balance is zero",
  journals_balanced: "Every journal balances",
  balances_match_entries: "Balances match the entries",
  last_balance_after_matches: "Running balances agree",
  entry_sequences_gapless: "No gaps in any wallet",
  held_matches_active_holds: "Holds add up",
  no_negative_balances: "No balance below zero",
  journals_audited: "Every journal audited",
  audit_chain_intact: "Audit chain unbroken",
};

/** One tile per Ledger invariant (M14.D5): green while it holds. */
export function InvariantTiles({ checks, loading }: { checks: InvariantCheck[] | undefined; loading?: boolean }) {
  if (!checks) {
    return (
      <div className="grid grid-cols-2 gap-2 sm:grid-cols-5">
        {Array.from({ length: 10 }, (_, index) => (
          <div key={index} className="h-[68px] animate-pulse rounded-xl bg-ink-100" aria-hidden={loading} />
        ))}
      </div>
    );
  }

  return (
    <ul className="grid grid-cols-2 gap-2 sm:grid-cols-5">
      {checks.map((check) => (
        <li
          key={check.name}
          title={`${check.description}\n${check.detail}`}
          className={cn("rounded-xl border px-3 py-2.5", check.passed ? "border-brand-200 bg-brand-50" : "border-red-200 bg-red-50")}
        >
          <div className="flex items-center gap-1.5">
            {check.passed ? <CheckCircle2 className="h-4 w-4 shrink-0 text-brand-600" aria-hidden /> : <XCircle className="h-4 w-4 shrink-0 text-red-600" aria-hidden />}
            <span className={cn("text-xs font-semibold", check.passed ? "text-brand-800" : "text-red-800")}>{check.passed ? "Holds" : `${check.violations.toLocaleString("en-PK")} broken`}</span>
          </div>
          <p className="mt-1 text-sm leading-tight font-medium text-ink-800">{invariantLabels[check.name] ?? check.description}</p>
        </li>
      ))}
    </ul>
  );
}

/** A note for staff who may watch but not drive. */
export function WatchOnly() {
  return (
    <p className="flex items-center gap-2 rounded-xl border border-ink-200 bg-white px-4 py-2.5 text-sm text-ink-600">
      <CircleDashed className="h-4 w-4 text-ink-400" aria-hidden />
      You can watch. Only admins can start traffic, break things or run scenarios.
    </p>
  );
}
