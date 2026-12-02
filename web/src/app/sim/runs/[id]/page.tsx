"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { ArrowLeft, Download, Square } from "lucide-react";
import Link from "next/link";
import { useParams } from "next/navigation";
import { useState } from "react";
import { PageHeader, StatTile } from "@/components/ops/ui";
import { LatencyChart, RateChart } from "@/components/sim/charts";
import { MoneyMap, TopFlows } from "@/components/sim/money-map";
import { ActionsTable, Checks, Events, InvariantTiles, Progress, RunStatus } from "@/components/sim/ui";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { isAdmin } from "@/lib/roles";
import { useSession } from "@/lib/session";
import { duration, invariantsOf, runIsLive, seriesFromTimeline, simKeys, simulationApi } from "@/lib/simulation";
import { useNow } from "@/lib/use-now";

/** One run's report (M14.D6), live while it runs, with the PDF to keep or send. */
export default function RunReportPage() {
  const { id } = useParams<{ id: string }>();
  const { user } = useSession();
  const admin = isAdmin(user);
  const now = useNow(1_000);
  const queryClient = useQueryClient();
  const run = useQuery({
    queryKey: simKeys.run(id),
    queryFn: () => simulationApi.run(id),
    refetchInterval: (query) => (query.state.data === undefined || runIsLive(query.state.data.status) ? 1_000 : false),
  });
  const cities = useQuery({ queryKey: simKeys.cities, queryFn: simulationApi.cities });
  const [problem, setProblem] = useState<string | null>(null);
  const cancel = useMutation({
    mutationFn: () => simulationApi.cancel(id),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: simKeys.run(id) }),
    onError: (error: Error) => setProblem(error.message),
  });
  const download = useMutation({ mutationFn: () => simulationApi.downloadReport(run.data!), onError: (error: Error) => setProblem(error.message) });

  if (run.error) {
    return (
      <div className="space-y-4">
        <BackLink />
        <Alert>{run.error.message}</Alert>
      </div>
    );
  }

  const report = run.data;
  if (!report) return <BackLink />;

  const live = runIsLive(report.status);
  const series = seriesFromTimeline(report.timeline, Date.parse(report.startedAt) + (report.timeline.at(-1)?.second ?? 0) * 1000);
  const invariants = invariantsOf(report);
  const held = report.checks.filter((check) => check.passed).length;
  const total = report.actions.filter((action) => !action.action.includes(".")).reduce((sum, action) => sum + action.total, 0);
  const failures = report.actions.reduce((sum, action) => sum + action.failed, 0);
  const parameters = Object.entries(report.parameters);

  return (
    <div className="space-y-6">
      <BackLink />
      <PageHeader
        title={`${report.scenario === "traffic" ? "Traffic" : report.scenario} · ${report.title}`}
        description={`Started ${new Date(report.startedAt).toLocaleString("en-PK", { timeZone: "Asia/Karachi" })} by ${report.startedBy}.`}
        actions={
          <>
            <RunStatus status={report.status} className="text-sm" />
            {admin && live && (
              <Button size="sm" variant="danger" onClick={() => cancel.mutate()} loading={cancel.isPending}>
                <Square className="h-4 w-4" aria-hidden /> Cancel
              </Button>
            )}
            <Button size="sm" variant="outline" onClick={() => download.mutate()} loading={download.isPending}>
              <Download className="h-4 w-4" aria-hidden /> PDF
            </Button>
          </>
        }
      />
      {problem && <Alert>{problem}</Alert>}
      {report.error && <Alert>{report.error}</Alert>}

      {live && (
        <Card className="space-y-2 p-4">
          <div className="flex justify-between text-sm">
            <span className="font-medium">{report.stage || "Starting"}</span>
            <span className="tabular text-ink-500">{report.progress}%</span>
          </div>
          <Progress value={report.progress} />
        </Card>
      )}

      <div className="grid grid-cols-2 gap-4 lg:grid-cols-4">
        <StatTile label="Took" value={duration(report.startedAt, report.finishedAt, now)} hint={live ? "So far" : undefined} />
        <StatTile
          label="Checks held"
          value={report.checks.length > 0 ? `${held} / ${report.checks.length}` : "—"}
          tone={report.checks.length === 0 ? "neutral" : held === report.checks.length ? "good" : "bad"}
        />
        <StatTile label="Actions" value={report.actions.length > 0 ? total.toLocaleString("en-PK") : "—"} hint={report.actions.length > 0 ? "Attempts, every kind" : "Steps of their own, see the checks"} />
        <StatTile label="Platform failures" value={failures.toLocaleString("en-PK")} tone={failures > 0 ? "warn" : "neutral"} />
      </div>

      {parameters.length > 0 && (
        <p className="text-sm text-ink-600">
          <span className="font-medium text-ink-800">Parameters: </span>
          {parameters.map(([name, value]) => `${name} ${value.toLocaleString("en-PK")}`).join(" · ")}
        </p>
      )}

      <div className="grid gap-6 xl:grid-cols-5">
        <Card className="space-y-2 p-4 xl:col-span-3">
          <h2 className="font-semibold">Checks</h2>
          <Checks checks={report.checks} running={live} />
        </Card>
        <Card className="space-y-2 p-4 xl:col-span-2">
          <h2 className="font-semibold">What happened</h2>
          <Events events={report.events} startedAt={report.startedAt} running={live} />
        </Card>
      </div>

      {series.length > 1 && (
        <Card className="space-y-3 p-4">
          <h2 className="font-semibold">Rate and latency</h2>
          <div className="grid gap-6 lg:grid-cols-2">
            <RateChart series={series} />
            <LatencyChart series={series} />
          </div>
        </Card>
      )}

      {report.flows.length > 0 && (
        <div className="grid gap-6 xl:grid-cols-5">
          <Card className="p-4 xl:col-span-3">
            <h2 className="mb-2 font-semibold">Where the money went</h2>
            <MoneyMap cities={cities.data ?? []} flows={report.flows} className="mx-auto max-w-[520px]" caption="Every payment accepted during the run." />
          </Card>
          <Card className="space-y-3 p-4 xl:col-span-2">
            <h2 className="font-semibold">Largest flows</h2>
            <TopFlows flows={report.flows} limit={10} empty="" />
          </Card>
        </div>
      )}

      {invariants && (
        <Card className="space-y-3 p-4">
          <div>
            <h2 className="font-semibold">Ledger invariants at the end</h2>
            <p className="text-sm text-ink-600">{invariants.healthy ? "The books balanced: every invariant held." : "An invariant was broken."}</p>
          </div>
          <InvariantTiles checks={invariants.checks} />
        </Card>
      )}

      {report.actions.length > 0 && (
        <section className="space-y-2">
          <h2 className="font-semibold">Per action</h2>
          <ActionsTable actions={report.actions} />
        </section>
      )}
    </div>
  );
}

function BackLink() {
  return (
    <Link href="/sim/runs" className="inline-flex items-center gap-1 text-sm font-medium text-brand-700 hover:underline">
      <ArrowLeft className="h-4 w-4" aria-hidden /> All runs
    </Link>
  );
}
