"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Pause, Play, Square, UserPlus } from "lucide-react";
import { useState, type FormEvent } from "react";
import { PageHeader, StatTile } from "@/components/ops/ui";
import { LatencyChart, RateChart } from "@/components/sim/charts";
import { ActionsTable, Progress, WatchOnly } from "@/components/sim/ui";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { isAdmin } from "@/lib/roles";
import { useSession } from "@/lib/session";
import { actionKinds, actionNames, formatRate, profileNames, seriesFromTimeline, simKeys, simulationApi, type ActionKind, type TrafficRequest } from "@/lib/simulation";
import { useNow } from "@/lib/use-now";
import { cn } from "@/lib/utils";

const profiles = ["student", "salaried", "shopkeeper", "agent", "fraudster"] as const;
const defaultMix: Record<string, number> = { student: 35, salaried: 45, shopkeeper: 12, agent: 8, fraudster: 0 };

/** Virtual users and traffic (M14.D1): grow the pool, then drive it at a chosen rate and watch every action. */
export default function TrafficPage() {
  const { user } = useSession();
  const admin = isAdmin(user);
  const now = useNow(1_000);
  const queryClient = useQueryClient();
  const users = useQuery({ queryKey: simKeys.users, queryFn: simulationApi.users, refetchInterval: (query) => (query.state.data?.growing?.running ? 1_500 : 10_000) });
  const traffic = useQuery({ queryKey: simKeys.traffic, queryFn: simulationApi.traffic, refetchInterval: 1_000 });

  const [wanted, setWanted] = useState("200");
  const [mix, setMix] = useState(defaultMix);
  const [tps, setTps] = useState("25");
  const [ramp, setRamp] = useState("10");
  const [seconds, setSeconds] = useState("120");
  const [byAction, setByAction] = useState(false);
  const [actionMix, setActionMix] = useState<Record<ActionKind, number>>({ P2PTransfer: 40, BankTransfer: 10, BillPayment: 15, TopUp: 10, QrPayment: 15, CashIn: 5, CheckBalance: 5 });
  const [only, setOnly] = useState<string[]>([]);
  const [problem, setProblem] = useState<string | null>(null);

  const done = (snapshot?: unknown) => {
    setProblem(null);
    if (snapshot) queryClient.setQueryData(simKeys.traffic, snapshot);
    void queryClient.invalidateQueries({ queryKey: simKeys.traffic });
  };
  const failed = (error: Error) => setProblem(error.message);

  const grow = useMutation({
    mutationFn: () => simulationApi.grow(Number(wanted), mix),
    onSuccess: (summary) => {
      setProblem(null);
      queryClient.setQueryData(simKeys.users, summary);
      void queryClient.invalidateQueries({ queryKey: simKeys.cities });
    },
    onError: failed,
  });
  const plan = (): TrafficRequest => ({
    targetTps: Number(tps),
    rampSeconds: Number(ramp),
    durationSeconds: Number(seconds),
    mix: byAction ? actionMix : null,
    profiles: only.length > 0 ? only : null,
  });
  const start = useMutation({ mutationFn: () => simulationApi.start(plan()), onSuccess: done, onError: failed });
  const change = useMutation({ mutationFn: () => simulationApi.change({ targetTps: Number(tps), rampSeconds: Number(ramp) }), onSuccess: done, onError: failed });
  const pause = useMutation({ mutationFn: simulationApi.pause, onSuccess: done, onError: failed });
  const resume = useMutation({ mutationFn: simulationApi.resume, onSuccess: done, onError: failed });
  const stop = useMutation({ mutationFn: simulationApi.stop, onSuccess: done, onError: failed });

  const snapshot = traffic.data;
  const state = snapshot?.state ?? "Idle";
  const running = state !== "Idle";
  const growing = users.data?.growing;
  const series = seriesFromTimeline(snapshot?.timeline ?? [], now);
  const totalMix = Object.values(mix).reduce((sum, weight) => sum + weight, 0);

  const submitTraffic = (event: FormEvent) => {
    event.preventDefault();
    if (running) change.mutate();
    else start.mutate();
  };

  return (
    <div className="space-y-6">
      <PageHeader title="Users and traffic" description="Virtual users are real WalletPK accounts, signed up through the gateway one phone each. Traffic releases their actions on schedule, whatever the platform's latency." />
      {!admin && <WatchOnly />}
      {problem && <Alert>{problem}</Alert>}

      <div className="grid gap-6 xl:grid-cols-2">
        <Card className="space-y-4 p-4">
          <div className="flex items-start justify-between gap-3">
            <div>
              <h2 className="font-semibold">Virtual users</h2>
              <p className="text-sm text-ink-600">
                <span className="tabular text-2xl font-bold text-ink-900">{(users.data?.total ?? 0).toLocaleString("en-PK")}</span> ready
                {users.data && users.data.frozen > 0 && <span className="text-red-700"> · {users.data.frozen} frozen by the fraud engine</span>}
              </p>
            </div>
          </div>
          <ul className="flex flex-wrap gap-2">
            {profiles.map((profile) => (
              <li key={profile} className="rounded-full bg-ink-100 px-3 py-1 text-sm">
                {profileNames[profile]} <span className="tabular font-semibold">{(users.data?.byProfile[profile] ?? 0).toLocaleString("en-PK")}</span>
              </li>
            ))}
          </ul>
          {growing?.running && (
            <div className="space-y-1">
              <div className="flex justify-between text-sm">
                <span>Signing up users…</span>
                <span className="tabular">
                  {growing.ready.toLocaleString("en-PK")} of {growing.wanted.toLocaleString("en-PK")}
                  {growing.failed > 0 && <span className="text-red-700"> · {growing.failed} failed</span>}
                </span>
              </div>
              <Progress value={(growing.ready / Math.max(growing.wanted, 1)) * 100} />
            </div>
          )}
          {growing?.lastProblem && <p className="text-xs text-amber-700">Last problem: {growing.lastProblem}</p>}

          {admin && (
            <form
              className="space-y-3 border-t border-ink-100 pt-4"
              onSubmit={(event) => {
                event.preventDefault();
                grow.mutate();
              }}
            >
              <label className="block text-sm font-medium">
                Grow the pool to
                <Input type="number" min={2} max={10_000} value={wanted} onChange={(event) => setWanted(event.target.value)} className="mt-1 w-40" />
              </label>
              <fieldset>
                <legend className="text-sm font-medium">New users&apos; mix</legend>
                <div className="mt-2 grid grid-cols-1 gap-x-8 gap-y-2 sm:grid-cols-2">
                  {profiles.map((profile) => (
                    <label key={profile} className="flex items-center gap-2 text-sm">
                      <span className="w-24 shrink-0">{profileNames[profile]}</span>
                      <input
                        type="range"
                        min={0}
                        max={100}
                        value={mix[profile] ?? 0}
                        onChange={(event) => setMix({ ...mix, [profile]: Number(event.target.value) })}
                        className="flex-1 accent-brand-600"
                        aria-label={`${profileNames[profile]} weight`}
                      />
                      <span className="tabular w-10 text-right text-ink-500">{totalMix > 0 ? Math.round(((mix[profile] ?? 0) / totalMix) * 100) : 0}%</span>
                    </label>
                  ))}
                </div>
              </fieldset>
              <Button type="submit" size="sm" loading={grow.isPending} disabled={totalMix === 0 || growing?.running}>
                <UserPlus className="h-4 w-4" aria-hidden /> Sign them up
              </Button>
            </form>
          )}
        </Card>

        <Card className="space-y-4 p-4">
          <div className="flex items-center justify-between gap-3">
            <h2 className="font-semibold">Traffic</h2>
            <span className={cn("rounded-full px-2.5 py-0.5 text-xs font-semibold", running ? (state === "Paused" ? "bg-amber-50 text-amber-800" : "bg-brand-50 text-brand-800") : "bg-ink-100 text-ink-600")}>
              {state}
              {running && snapshot && ` · ${Math.floor(snapshot.elapsedSeconds)} s`}
            </span>
          </div>

          {admin ? (
            <form className="space-y-3" onSubmit={submitTraffic}>
              <div className="grid grid-cols-3 gap-3">
                <label className="text-sm font-medium">
                  Actions / s
                  <Input type="number" min={0.1} max={2_000} step="any" value={tps} onChange={(event) => setTps(event.target.value)} className="mt-1" />
                </label>
                <label className="text-sm font-medium">
                  Ramp (s)
                  <Input type="number" min={0} max={3_600} value={ramp} onChange={(event) => setRamp(event.target.value)} className="mt-1" />
                </label>
                <label className="text-sm font-medium">
                  Run for (s)
                  <Input type="number" min={0} max={86_400} value={seconds} onChange={(event) => setSeconds(event.target.value)} className="mt-1" disabled={running} title="0: until stopped" />
                </label>
              </div>

              {!running && (
                <>
                  <fieldset>
                    <legend className="text-sm font-medium">Who takes part</legend>
                    <div className="mt-1 flex flex-wrap gap-2">
                      {profiles.map((profile) => {
                        const chosen = only.includes(profile);
                        return (
                          <button
                            key={profile}
                            type="button"
                            aria-pressed={chosen}
                            onClick={() => setOnly(chosen ? only.filter((name) => name !== profile) : [...only, profile])}
                            className={cn("rounded-full px-3 py-1 text-sm ring-1 ring-inset", chosen ? "bg-brand-600 text-white ring-brand-600" : "bg-white text-ink-700 ring-ink-200 hover:bg-ink-50")}
                          >
                            {profileNames[profile]}
                          </button>
                        );
                      })}
                    </div>
                    <p className="mt-1 text-xs text-ink-500">{only.length === 0 ? "Everyone in the pool." : "Only these profiles."}</p>
                  </fieldset>

                  <label className="flex items-center gap-2 text-sm">
                    <input type="checkbox" checked={byAction} onChange={(event) => setByAction(event.target.checked)} className="accent-brand-600" />
                    Set the action mix myself (otherwise each user acts as its profile does)
                  </label>
                  {byAction && (
                    <div className="grid grid-cols-1 gap-x-8 gap-y-2 sm:grid-cols-2">
                      {actionKinds.map((kind) => (
                        <label key={kind} className="flex items-center gap-2 text-sm">
                          <span className="w-28 shrink-0">{actionNames[kind]}</span>
                          <input
                            type="range"
                            min={0}
                            max={100}
                            value={actionMix[kind]}
                            onChange={(event) => setActionMix({ ...actionMix, [kind]: Number(event.target.value) })}
                            className="flex-1 accent-brand-600"
                            aria-label={`${actionNames[kind]} weight`}
                          />
                          <span className="tabular w-8 text-right text-ink-500">{actionMix[kind]}</span>
                        </label>
                      ))}
                    </div>
                  )}
                </>
              )}

              <div className="flex flex-wrap gap-2">
                <Button type="submit" size="sm" loading={start.isPending || change.isPending}>
                  <Play className="h-4 w-4" aria-hidden /> {running ? "Change the rate" : "Start traffic"}
                </Button>
                {running && (
                  <>
                    {state === "Paused" ? (
                      <Button type="button" size="sm" variant="outline" onClick={() => resume.mutate()} loading={resume.isPending}>
                        <Play className="h-4 w-4" aria-hidden /> Resume
                      </Button>
                    ) : (
                      <Button type="button" size="sm" variant="outline" onClick={() => pause.mutate()} loading={pause.isPending}>
                        <Pause className="h-4 w-4" aria-hidden /> Pause
                      </Button>
                    )}
                    <Button type="button" size="sm" variant="danger" onClick={() => stop.mutate()} loading={stop.isPending}>
                      <Square className="h-4 w-4" aria-hidden /> Stop
                    </Button>
                  </>
                )}
              </div>
            </form>
          ) : (
            <p className="text-sm text-ink-600">{running ? `Running at ${formatRate(snapshot?.targetTps ?? 0)} actions a second.` : "No traffic is running."}</p>
          )}

          <div className="grid grid-cols-3 gap-3">
            <StatTile label="Answered / s" value={formatRate(snapshot?.achievedTps ?? 0)} hint={`of ${formatRate(snapshot?.targetTps ?? 0)} asked`} />
            <StatTile label="In flight" value={snapshot?.inFlight ?? 0} />
            <StatTile label="Users" value={snapshot?.users ?? 0} />
          </div>
        </Card>
      </div>

      {series.length > 1 && (
        <Card className="grid gap-6 p-4 lg:grid-cols-2">
          <RateChart series={series} />
          <LatencyChart series={series} />
        </Card>
      )}

      <section className="space-y-2">
        <h2 className="font-semibold">Per action</h2>
        <ActionsTable actions={snapshot?.actions ?? []} />
        <p className="text-xs text-ink-500">
          Declined: refused for a business reason the user sees (no money, a limit, the fraud engine). Failed: the platform broke (5xx, a timeout). Skipped: not started because too many were already waiting for an answer. &quot;.completed&quot; rows follow transfers to the end.
        </p>
      </section>
    </div>
  );
}
