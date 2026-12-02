"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { RefreshCw } from "lucide-react";
import { useState } from "react";
import { PageHeader, StatTile, Table, When } from "@/components/ops/ui";
import { InvariantTiles } from "@/components/sim/ui";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { invariantLabel, triggerNames } from "@/lib/invariants";
import { opsApi, opsKeys, type InvariantRunSummary } from "@/lib/ops";
import { cn } from "@/lib/utils";

/**
 * Invariant history (M14.C6): every run of the Ledger's checker is kept (the 15-minute schedule, staff checks,
 * simulations, daily reports), so staff can see whether and when the books stopped balancing.
 */
export default function InvariantHistoryPage() {
  const queryClient = useQueryClient();
  const [failuresOnly, setFailuresOnly] = useState(false);
  const [older, setOlder] = useState<InvariantRunSummary[]>([]);
  const [cursor, setCursor] = useState<string | null>(null);
  const [selected, setSelected] = useState<string | null>(null);

  const filter = { failuresOnly };
  const history = useQuery({ queryKey: opsKeys.invariantHistory(filter), queryFn: () => opsApi.invariantHistory(filter), refetchInterval: 15_000 });
  const more = useMutation({
    mutationFn: (before: string) => opsApi.invariantHistory({ ...filter, before }),
    onSuccess: (page) => {
      setOlder((current) => [...current, ...page.items]);
      setCursor(page.nextBefore);
    },
  });
  const check = useMutation({
    mutationFn: opsApi.checkInvariantsNow,
    onSuccess: (run) => {
      setSelected(run.id);
      queryClient.setQueryData(opsKeys.invariants, run);
      void queryClient.invalidateQueries({ queryKey: ["ops", "invariants", "history"] });
    },
  });
  const detail = useQuery({ queryKey: opsKeys.invariantRun(selected ?? "none"), queryFn: () => opsApi.invariantRun(selected!), enabled: selected !== null });

  const runs = [...(history.data?.items ?? []), ...older];
  const nextBefore = older.length > 0 ? cursor : (history.data?.nextBefore ?? null);
  const stats = history.data?.stats;
  const strip = [...(history.data?.items ?? [])].reverse();

  const switchFilter = (value: boolean) => {
    setFailuresOnly(value);
    setOlder([]);
    setCursor(null);
  };

  return (
    <div className="space-y-6">
      <PageHeader
        title="Invariant history"
        description="Every run of the Ledger's ten checks is kept: the 15-minute schedule, checks staff ask for, the end of each simulation and the daily report. Healthy runs staff asked for are kept a week, everything else 90 days."
        actions={
          <Button size="sm" variant="outline" onClick={() => check.mutate()} loading={check.isPending}>
            <RefreshCw className="h-4 w-4" aria-hidden /> Check now
          </Button>
        }
      />
      {(history.error || check.error) && <Alert>{(history.error ?? check.error)?.message}</Alert>}

      <div className="grid grid-cols-2 gap-4 lg:grid-cols-4">
        <StatTile
          label="Last 24 hours"
          value={stats ? `${stats.runsLastDay.toLocaleString("en-PK")} runs` : "…"}
          tone={stats && stats.violationsLastDay > 0 ? "bad" : "good"}
          hint={stats ? (stats.violationsLastDay > 0 ? `${stats.violationsLastDay} found a broken invariant` : "Every one balanced") : undefined}
        />
        <StatTile
          label="Last 7 days"
          value={stats ? `${stats.runsLastWeek.toLocaleString("en-PK")} runs` : "…"}
          tone={stats && stats.violationsLastWeek > 0 ? "warn" : "good"}
          hint={stats ? (stats.violationsLastWeek > 0 ? `${stats.violationsLastWeek} found a broken invariant` : "Every one balanced") : undefined}
        />
        <StatTile label="Last violation" value={stats?.lastViolationAt ? <When at={stats.lastViolationAt} /> : "None"} tone={stats?.lastViolationAt ? "warn" : "good"} hint="In the kept history" />
        <StatTile label="Kept since" value={stats?.keptSince ? <When at={stats.keptSince} /> : "—"} />
      </div>

      {strip.length > 0 && !failuresOnly && (
        <Card className="space-y-2 p-4">
          <div className="flex items-center justify-between text-sm">
            <h2 className="font-semibold">The latest {strip.length} runs</h2>
            <span className="text-xs text-ink-500">Oldest left, newest right</span>
          </div>
          <div className="flex h-10 items-end gap-0.5" role="list" aria-label="Recent runs">
            {strip.map((run) => (
              <button
                key={run.id}
                type="button"
                role="listitem"
                onClick={() => setSelected(run.id)}
                title={`${new Date(run.checkedAt).toLocaleString("en-PK", { timeZone: "Asia/Karachi" })}: ${run.healthy ? "balanced" : `${run.failed.length} failed`} (${triggerNames[run.trigger] ?? run.trigger})`}
                className={cn(
                  "min-w-1 max-w-4 flex-1 rounded-sm transition-opacity hover:opacity-70",
                  run.healthy ? "h-6 bg-brand-400" : "h-10 bg-red-500",
                  selected === run.id && "ring-2 ring-ink-900 ring-offset-1",
                )}
              />
            ))}
          </div>
        </Card>
      )}

      {selected && (
        <Card className="space-y-3 p-4">
          <div className="flex items-start justify-between gap-3">
            <div>
              <h2 className="font-semibold">{detail.data ? (detail.data.healthy ? "The books balanced" : "An invariant was broken") : "Loading the run…"}</h2>
              {detail.data && (
                <p className="text-sm text-ink-600">
                  <When at={detail.data.checkedAt} /> · {triggerNames[detail.data.trigger] ?? detail.data.trigger}
                  {detail.data.requestedBy && ` by ${detail.data.requestedBy}`} · {detail.data.durationMilliseconds} ms
                </p>
              )}
            </div>
            <button type="button" onClick={() => setSelected(null)} className="text-sm font-medium text-ink-500 hover:text-ink-800">
              Close
            </button>
          </div>
          {detail.error && <Alert>{detail.error.message}</Alert>}
          {detail.data && <InvariantTiles checks={detail.data.checks} />}
          {detail.data?.checks
            .filter((item) => !item.passed)
            .map((item) => (
              <p key={item.name} className="rounded-xl bg-red-50 px-3 py-2 text-sm text-red-900">
                <span className="font-semibold">{invariantLabel(item.name, item.description)}: </span>
                {item.detail}
              </p>
            ))}
        </Card>
      )}

      <div className="flex items-center gap-3">
        <label className="flex items-center gap-2 text-sm">
          <input type="checkbox" className="accent-brand-600" checked={failuresOnly} onChange={(event) => switchFilter(event.target.checked)} />
          Only runs that found a broken invariant
        </label>
      </div>

      <Table head={["When", "Result", "Why", "By", "Took"]} empty={runs.length === 0 && !history.isLoading && (failuresOnly ? "No run has ever found a broken invariant." : "No runs kept yet.")}>
        {runs.map((run) => (
          <tr key={run.id} onClick={() => setSelected(run.id)} className={cn("cursor-pointer hover:bg-ink-50", selected === run.id && "bg-ink-50")}>
            <td className="px-4 py-2.5 whitespace-nowrap">
              <When at={run.checkedAt} />
            </td>
            <td className="px-4 py-2.5">
              {run.healthy ? (
                <span className="font-medium text-brand-700">Balanced ({run.checks} checks)</span>
              ) : (
                <span className="font-medium text-red-700">
                  {run.failed.length} failed: {run.failed.map((name) => invariantLabel(name)).join(", ")}
                </span>
              )}
            </td>
            <td className="px-4 py-2.5 text-ink-600">{triggerNames[run.trigger] ?? run.trigger}</td>
            <td className="px-4 py-2.5 text-xs text-ink-500">{run.requestedBy ?? "—"}</td>
            <td className="tabular px-4 py-2.5 text-ink-600">{run.durationMilliseconds} ms</td>
          </tr>
        ))}
      </Table>
      {nextBefore && (
        <div className="text-center">
          <Button variant="outline" size="sm" onClick={() => more.mutate(nextBefore)} loading={more.isPending}>
            Load older
          </Button>
        </div>
      )}
    </div>
  );
}
