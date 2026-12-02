"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { FileText, FlaskConical, RefreshCw, Users } from "lucide-react";
import Link from "next/link";
import { LiveBadge } from "@/components/live-badge";
import { PageHeader, StatTile } from "@/components/ops/ui";
import { LatencyChart, RateChart } from "@/components/sim/charts";
import { MoneyMap, TopFlows } from "@/components/sim/money-map";
import { Checks, InvariantTiles, Progress, RunStatus } from "@/components/sim/ui";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { opsApi, opsKeys } from "@/lib/ops";
import { isAdmin } from "@/lib/roles";
import { useSession } from "@/lib/session";
import { duration, formatRate, runIsLive, seriesFromTimeline, simKeys, simulationApi } from "@/lib/simulation";
import { useNow } from "@/lib/use-now";
import { useSimulationLive } from "@/lib/use-simulation-live";

/** Figures older than this mean nothing is running (the simulator publishes every second while it is). */
const staleAfterMs = 4_000;

/**
 * The Simulation Control Center (M14.D): what the simulator is doing this second, where the money is moving,
 * the scenario in progress, and whether the Ledger's books still balance.
 */
export default function ControlCenter() {
  const { user } = useSession();
  const admin = isAdmin(user);
  const queryClient = useQueryClient();
  const now = useNow(1_000);
  const live = useSimulationLive();

  const traffic = useQuery({ queryKey: simKeys.traffic, queryFn: simulationApi.traffic, refetchInterval: 2_000 });
  const runs = useQuery({ queryKey: simKeys.runs, queryFn: () => simulationApi.runs(10), refetchInterval: 3_000 });
  const cities = useQuery({ queryKey: simKeys.cities, queryFn: simulationApi.cities, refetchInterval: 15_000 });

  const fresh = live.latest !== null && now - Date.parse(live.latest.at) < staleAfterMs ? live.latest : null;
  const runningId = fresh?.runId ?? runs.data?.find((run) => runIsLive(run.status))?.id ?? null;
  const current = useQuery({
    queryKey: simKeys.run(runningId ?? "none"),
    queryFn: () => simulationApi.run(runningId!),
    enabled: runningId !== null,
    refetchInterval: (query) => (runIsLive(query.state.data?.status) ? 1_500 : false),
  });
  const busy = fresh !== null || traffic.data?.state === "Running" || runIsLive(current.data?.status);
  const invariants = useQuery({ queryKey: opsKeys.invariants, queryFn: opsApi.invariants, refetchInterval: busy ? 10_000 : 30_000 });
  const recheck = useMutation({
    mutationFn: opsApi.checkInvariantsNow,
    onSuccess: (report) => queryClient.setQueryData(opsKeys.invariants, report),
  });

  const snapshot = traffic.data;
  const series = fresh && live.series.length > 1 ? live.series : seriesFromTimeline(snapshot?.timeline ?? [], now);
  const flows = fresh?.flows ?? snapshot?.flows ?? [];
  const state = fresh?.state ?? snapshot?.state ?? "Idle";
  const what = fresh ? (fresh.scenario === "traffic" ? "Traffic" : fresh.scenario) : runIsLive(current.data?.status) ? current.data!.scenario : state === "Idle" ? "Idle" : "Traffic";
  const failed = fresh?.failed ?? snapshot?.actions.reduce((sum, action) => sum + action.failed + action.throttled, 0) ?? 0;
  const answered = fresh ? fresh.succeeded + fresh.declined : (snapshot?.actions.reduce((sum, action) => sum + action.succeeded + action.declined, 0) ?? 0);
  const unreachable = traffic.error ?? runs.error;
  const report = current.data;

  return (
    <div className="space-y-6">
      <PageHeader
        title="Simulation Control Center"
        description="Virtual users drive WalletPK through the gateway like real phones. Break its providers and infrastructure on purpose and watch it cope."
        actions={
          <>
            <LiveBadge state={live.state} className="bg-ink-800" />
            {admin && (
              <>
                <Link href="/sim/traffic" className="inline-flex h-9 items-center gap-1.5 rounded-xl border border-ink-200 bg-white px-3 text-sm font-semibold text-ink-800 hover:bg-ink-50">
                  <Users className="h-4 w-4" aria-hidden /> Traffic
                </Link>
                <Link href="/sim/scenarios" className="inline-flex h-9 items-center gap-1.5 rounded-xl bg-brand-600 px-3 text-sm font-semibold text-white hover:bg-brand-700">
                  <FlaskConical className="h-4 w-4" aria-hidden /> Run a scenario
                </Link>
              </>
            )}
          </>
        }
      />

      {unreachable && <Alert>The Simulation service did not answer: {unreachable.message}. It runs only when the platform is in Development.</Alert>}

      <div className="grid grid-cols-2 gap-4 lg:grid-cols-3 xl:grid-cols-6">
        <StatTile label="Now" value={what} tone={what === "Idle" ? "neutral" : "good"} hint={state === "Paused" ? "Paused" : fresh?.stage ?? (what === "Idle" ? "Nothing running" : "Running")} />
        <StatTile label="Answered / s" value={formatRate(fresh?.achievedTps ?? snapshot?.achievedTps ?? 0)} hint={`Asked for ${formatRate(fresh?.targetTps ?? snapshot?.targetTps ?? 0)} / s`} />
        <StatTile label="p95 latency" value={`${Math.round(fresh?.p95Ms ?? series.at(-1)?.p95Ms ?? 0)} ms`} hint="Last full second" />
        <StatTile label="In flight" value={(fresh?.inFlight ?? snapshot?.inFlight ?? 0).toLocaleString("en-PK")} hint="Waiting for an answer" />
        <StatTile label="Users taking part" value={(fresh?.users ?? snapshot?.users ?? 0).toLocaleString("en-PK")} hint="Virtual phones" />
        <StatTile
          label="Failures"
          value={failed.toLocaleString("en-PK")}
          tone={failed > 0 ? "warn" : "neutral"}
          hint={answered > 0 ? `${((failed / Math.max(answered + failed, 1)) * 100).toFixed(2)}% of ${(answered + failed).toLocaleString("en-PK")}` : "5xx, timeouts, throttling"}
        />
      </div>

      <div className="grid gap-6 xl:grid-cols-5">
        <Card className="p-4 xl:col-span-3">
          <div className="mb-2 flex items-center justify-between">
            <h2 className="font-semibold">Money moving now</h2>
            <span className="text-xs text-ink-500">Last 10 seconds</span>
          </div>
          <MoneyMap
            cities={cities.data ?? []}
            flows={flows}
            className="mx-auto max-w-[560px]"
            caption="A dot grows with the virtual users living in the city; a red ring means some were frozen. Arcs are payments accepted: wallet to wallet, QR, cash-in, and bills, bank transfers and top-ups to the provider's head office."
          />
        </Card>

        <div className="space-y-6 xl:col-span-2">
          <Card className="space-y-3 p-4">
            <h2 className="font-semibold">Largest flows</h2>
            <TopFlows flows={flows} empty="No money is moving. Start traffic or a scenario to see it here." />
          </Card>

          <Card className="space-y-3 p-4">
            <div className="flex items-center justify-between gap-2">
              <h2 className="font-semibold">{report ? (report.scenario === "traffic" ? report.title : `${report.scenario} · ${report.title}`) : "Scenario"}</h2>
              {report && <RunStatus status={report.status} />}
            </div>
            {report ? (
              <>
                <div className="space-y-1">
                  <div className="flex justify-between text-sm">
                    <span className="text-ink-700">{report.stage || "Starting"}</span>
                    <span className="tabular text-ink-500">{duration(report.startedAt, report.finishedAt, now)}</span>
                  </div>
                  <Progress value={report.progress} />
                </div>
                <Checks checks={report.checks} running={runIsLive(report.status)} />
                <Link href={`/sim/runs/${report.id}`} className="inline-flex items-center gap-1 text-sm font-medium text-brand-700 hover:underline">
                  <FileText className="h-4 w-4" aria-hidden /> Open the report
                </Link>
              </>
            ) : (
              <p className="text-sm text-ink-500">
                No scenario is running.{" "}
                {runs.data?.[0] && (
                  <>
                    The last run, <Link href={`/sim/runs/${runs.data[0].id}`} className="font-medium text-brand-700 hover:underline">{runs.data[0].scenario}</Link>, {" "}
                    <RunStatus status={runs.data[0].status} />.
                  </>
                )}
              </p>
            )}
          </Card>
        </div>
      </div>

      <Card className="space-y-4 p-4">
        <div className="flex items-center justify-between">
          <h2 className="font-semibold">Rate and latency</h2>
          <span className="text-xs text-ink-500">{fresh ? "Live, every second" : "The last minute the engine recorded"}</span>
        </div>
        {series.length > 1 ? (
          <div className="grid gap-6 lg:grid-cols-2">
            <RateChart series={series} />
            <LatencyChart series={series} />
          </div>
        ) : (
          <p className="py-8 text-center text-sm text-ink-500">The charts fill in once traffic or a scenario runs.</p>
        )}
      </Card>

      <Card className="space-y-3 p-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div>
            <h2 className="font-semibold">Ledger invariants</h2>
            <p className="text-sm text-ink-600">
              {invariants.data
                ? `${invariants.data.healthy ? "The books balance." : "An invariant is broken."} Checked ${new Date(invariants.data.checkedAt).toLocaleTimeString("en-PK")} in ${invariants.data.durationMilliseconds} ms, every ${busy ? 10 : 30} s.`
                : "Checking the books…"}
            </p>
          </div>
          <Button variant="outline" size="sm" onClick={() => recheck.mutate()} loading={recheck.isPending}>
            <RefreshCw className="h-4 w-4" aria-hidden /> Check now
          </Button>
        </div>
        {invariants.error && <Alert>{invariants.error.message}</Alert>}
        <InvariantTiles checks={invariants.data?.checks} loading={invariants.isLoading} />
      </Card>
    </div>
  );
}
