"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { FlaskConical, Play } from "lucide-react";
import Link from "next/link";
import { useRouter } from "next/navigation";
import { useState } from "react";
import { PageHeader } from "@/components/ops/ui";
import { Progress, RunStatus, WatchOnly } from "@/components/sim/ui";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { isAdmin } from "@/lib/roles";
import { useSession } from "@/lib/session";
import { clampParameter, parameterStep, runIsLive, simKeys, simulationApi, type ScenarioView } from "@/lib/simulation";

/** The scenario launcher (M14.D3): S1–S8 with their parameters; a run opens its live report. */
export default function ScenariosPage() {
  const { user } = useSession();
  const admin = isAdmin(user);
  const router = useRouter();
  const queryClient = useQueryClient();
  const scenarios = useQuery({ queryKey: simKeys.scenarios, queryFn: simulationApi.scenarios });
  const runs = useQuery({ queryKey: simKeys.runs, queryFn: () => simulationApi.runs(10), refetchInterval: 3_000 });
  const traffic = useQuery({ queryKey: simKeys.traffic, queryFn: simulationApi.traffic, refetchInterval: 3_000 });
  const [problem, setProblem] = useState<string | null>(null);

  const run = useMutation({
    mutationFn: ({ id, parameters }: { id: string; parameters: Record<string, number> }) => simulationApi.runScenario(id, parameters),
    onSuccess: (started) => {
      void queryClient.invalidateQueries({ queryKey: simKeys.runs });
      router.push(`/sim/runs/${started.id}`);
    },
    onError: (error: Error) => setProblem(error.message),
  });

  const running = runs.data?.find((candidate) => runIsLive(candidate.status));
  const trafficOn = traffic.data !== undefined && traffic.data.state !== "Idle";
  const lastRun = (id: string) => runs.data?.find((candidate) => candidate.scenario === id);

  return (
    <div className="space-y-6">
      <PageHeader
        title="Scenarios"
        description="Each sets its scene, runs, checks what should be true and ends with the Ledger's invariant checks. Whatever it broke is put back however it ends."
      />
      {!admin && <WatchOnly />}
      {problem && <Alert>{problem}</Alert>}
      {running && (
        <Alert tone="info" className="flex flex-wrap items-center gap-3">
          <span className="flex-1">
            {running.scenario} · {running.title} is running: {running.stage || "starting"}.
          </span>
          <Progress value={running.progress} className="w-40" />
          <Link href={`/sim/runs/${running.id}`} className="font-semibold underline">
            Watch it
          </Link>
        </Alert>
      )}
      {!running && trafficOn && <Alert tone="info">Traffic is running. Stop it on the Users and traffic page before starting a scenario.</Alert>}

      <div className="grid gap-6 xl:grid-cols-2">
        {(scenarios.data ?? []).map((scenario) => (
          <ScenarioCard
            key={scenario.info.id}
            scenario={scenario}
            admin={admin}
            blocked={running !== undefined || trafficOn}
            starting={run.isPending && run.variables?.id === scenario.info.id}
            last={lastRun(scenario.info.id)}
            onRun={(parameters) => {
              setProblem(null);
              run.mutate({ id: scenario.info.id, parameters });
            }}
          />
        ))}
      </div>
    </div>
  );
}

function ScenarioCard({
  scenario,
  admin,
  blocked,
  starting,
  last,
  onRun,
}: {
  scenario: ScenarioView;
  admin: boolean;
  blocked: boolean;
  starting: boolean;
  last: { id: string; status: string } | undefined;
  onRun: (parameters: Record<string, number>) => void;
}) {
  const { info, available } = scenario;
  const [values, setValues] = useState<Record<string, number>>(() => Object.fromEntries(info.parameters.map((parameter) => [parameter.name, parameter.default])));

  return (
    <Card className="flex flex-col gap-3 p-4">
      <div className="flex items-start justify-between gap-3">
        <div className="flex items-start gap-3">
          <span className="grid h-10 w-12 shrink-0 place-items-center rounded-xl bg-ink-900 text-sm font-bold text-white">{info.id}</span>
          <div>
            <h2 className="font-semibold">{info.title}</h2>
            <p className="text-sm text-ink-600">{info.description}</p>
          </div>
        </div>
        {last && (
          <Link href={`/sim/runs/${last.id}`} className="shrink-0" title="The last run's report">
            <RunStatus status={last.status} />
          </Link>
        )}
      </div>
      <p className="rounded-xl bg-brand-50 px-3 py-2 text-sm text-brand-900">
        <span className="font-semibold">Passes when: </span>
        {info.pass}
      </p>

      {info.parameters.length > 0 && (
        <div className="space-y-2">
          {info.parameters.map((parameter) => {
            const step = parameterStep(parameter);
            const value = values[parameter.name];
            return (
              <label key={parameter.name} className="grid grid-cols-[1fr_auto] items-center gap-x-3 text-sm">
                <span className="col-span-2 text-ink-700">{parameter.description}</span>
                <input
                  type="range"
                  min={parameter.min}
                  max={parameter.max}
                  step={step}
                  value={value}
                  disabled={!admin}
                  onChange={(event) => setValues({ ...values, [parameter.name]: Number(event.target.value) })}
                  className="accent-brand-600"
                  aria-label={parameter.description}
                />
                <input
                  type="number"
                  min={parameter.min}
                  max={parameter.max}
                  step={step}
                  value={value}
                  disabled={!admin}
                  onChange={(event) => setValues({ ...values, [parameter.name]: clampParameter(parameter, Number(event.target.value)) })}
                  className="tabular h-8 w-24 rounded-lg border border-ink-200 px-2 text-right"
                  aria-label={`${parameter.description} (number)`}
                />
              </label>
            );
          })}
        </div>
      )}

      <div className="mt-auto flex items-center justify-between gap-3 pt-1">
        <p className="text-xs text-ink-500">{available ? "" : "Needs the simulator to control containers (docker compose mounts the Docker socket)."}</p>
        {admin && (
          <Button size="sm" onClick={() => onRun(values)} loading={starting} disabled={!available || blocked}>
            {starting ? <FlaskConical className="h-4 w-4" aria-hidden /> : <Play className="h-4 w-4" aria-hidden />} Run {info.id}
          </Button>
        )}
      </div>
    </Card>
  );
}
