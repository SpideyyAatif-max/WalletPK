"use client";

import { useQuery } from "@tanstack/react-query";
import { Download } from "lucide-react";
import Link from "next/link";
import { useState } from "react";
import { PageHeader, Table, When } from "@/components/ops/ui";
import { RunStatus } from "@/components/sim/ui";
import { Alert } from "@/components/ui/card";
import { duration, simKeys, simulationApi, type SimulationRun } from "@/lib/simulation";
import { useNow } from "@/lib/use-now";

/** Every scenario run and traffic session, newest first (M14.D6). */
export default function RunsPage() {
  const now = useNow(1_000);
  const runs = useQuery({ queryKey: [...simKeys.runs, "all"], queryFn: () => simulationApi.runs(100), refetchInterval: 5_000 });
  const [problem, setProblem] = useState<string | null>(null);

  const download = (run: SimulationRun) => {
    setProblem(null);
    simulationApi.downloadReport(run).catch((error: Error) => setProblem(error.message));
  };

  return (
    <div className="space-y-4">
      <PageHeader title="Run reports" description="Each run keeps its parameters, checks, per-action figures, a per-second timeline, where the money went and the Ledger's invariants at the end." />
      {(problem || runs.error) && <Alert>{problem ?? runs.error?.message}</Alert>}
      <Table head={["Run", "Status", "Checks", "Started", "Took", "By", ""]} empty={runs.data?.length === 0 && "No runs yet. Start traffic or a scenario."}>
        {(runs.data ?? []).map((run) => (
          <tr key={run.id} className="hover:bg-ink-50">
            <td className="px-4 py-2.5">
              <Link href={`/sim/runs/${run.id}`} className="font-medium text-brand-700 hover:underline">
                {run.scenario === "traffic" ? "Traffic" : run.scenario} · {run.title}
              </Link>
            </td>
            <td className="px-4 py-2.5">
              <RunStatus status={run.status} />
            </td>
            <td className="tabular px-4 py-2.5">{run.checks.length > 0 ? `${run.checks.filter((check) => check.passed).length} of ${run.checks.length}` : "—"}</td>
            <td className="px-4 py-2.5 text-ink-600">
              <When at={run.startedAt} />
            </td>
            <td className="tabular px-4 py-2.5 text-ink-600">{duration(run.startedAt, run.finishedAt, now)}</td>
            <td className="px-4 py-2.5 text-xs text-ink-500">{run.startedBy}</td>
            <td className="px-4 py-2.5 text-right">
              <button type="button" onClick={() => download(run)} className="rounded-lg p-1.5 text-ink-500 hover:bg-ink-100" aria-label={`Download the ${run.scenario} report as a PDF`}>
                <Download className="h-4 w-4" aria-hidden />
              </button>
            </td>
          </tr>
        ))}
      </Table>
    </div>
  );
}
