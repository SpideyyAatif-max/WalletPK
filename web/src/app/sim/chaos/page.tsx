"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { Power, PowerOff, RotateCcw, SlidersHorizontal, X } from "lucide-react";
import { useState } from "react";
import { PageHeader, When } from "@/components/ops/ui";
import { WatchOnly } from "@/components/sim/ui";
import { Button } from "@/components/ui/button";
import { Alert, Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { isAdmin } from "@/lib/roles";
import { useSession } from "@/lib/session";
import { describeFault, faultPresets, providerGroups, providerName, simKeys, simulationApi, type ProviderFault, type ProviderFaults } from "@/lib/simulation";
import { useNow } from "@/lib/use-now";
import { cn } from "@/lib/utils";

const durations = [
  { seconds: 30, label: "30 s" },
  { seconds: 60, label: "1 min" },
  { seconds: 120, label: "2 min" },
  { seconds: 300, label: "5 min" },
  { seconds: 0, label: "Until cleared" },
];
const operations = ["lookup", "pay", "status", "other"] as const;

/** The chaos panel (M14.D2): make any mock provider slow, flaky or down, and stop infrastructure containers. */
export default function ChaosPage() {
  const { user } = useSession();
  const admin = isAdmin(user);
  const now = useNow(1_000);
  const queryClient = useQueryClient();
  const chaos = useQuery({ queryKey: simKeys.chaos, queryFn: simulationApi.chaos, refetchInterval: 2_000 });
  const [lasting, setLasting] = useState(60);
  const [custom, setCustom] = useState<string | null>(null);
  const [problem, setProblem] = useState<string | null>(null);

  const after = {
    onSuccess: () => {
      setProblem(null);
      void queryClient.invalidateQueries({ queryKey: simKeys.chaos });
    },
    onError: (error: Error) => setProblem(error.message),
  };
  const set = useMutation({ mutationFn: ({ provider, fault }: { provider: string; fault: ProviderFault }) => simulationApi.setFault(provider, fault), ...after });
  const clear = useMutation({ mutationFn: simulationApi.clearFault, ...after });
  const stopContainer = useMutation({ mutationFn: simulationApi.stopContainer, ...after });
  const startContainer = useMutation({ mutationFn: simulationApi.startContainer, ...after });
  const calm = useMutation({ mutationFn: simulationApi.calm, ...after });

  const groups = providerGroups(chaos.data);
  const presets = faultPresets(lasting === 0 ? 0 : lasting);
  const active = groups.flatMap((group) => group.providers).filter((provider) => provider.faults);
  const stopped = (chaos.data?.containers ?? []).filter((container) => container.state !== "running");

  return (
    <div className="space-y-6">
      <PageHeader
        title="Chaos"
        description="Break the outside world on purpose: the mock banks, billers, networks, NADRA and messaging, and the infrastructure containers. Faults lift by themselves after the time you pick."
        actions={
          admin && (
            <Button variant="outline" size="sm" onClick={() => calm.mutate()} loading={calm.isPending} disabled={active.length === 0 && stopped.length === 0}>
              <RotateCcw className="h-4 w-4" aria-hidden /> Put everything back
            </Button>
          )
        }
      />
      {!admin && <WatchOnly />}
      {(problem || chaos.error) && <Alert>{problem ?? chaos.error?.message}</Alert>}

      {admin && (
        <Card className="flex flex-wrap items-center gap-3 p-4">
          <span className="text-sm font-medium">New faults last</span>
          <div className="flex flex-wrap gap-1.5" role="radiogroup" aria-label="How long new faults last">
            {durations.map((option) => (
              <button
                key={option.seconds}
                type="button"
                role="radio"
                aria-checked={lasting === option.seconds}
                onClick={() => setLasting(option.seconds)}
                className={cn("rounded-full px-3 py-1 text-sm ring-1 ring-inset", lasting === option.seconds ? "bg-ink-900 text-white ring-ink-900" : "bg-white text-ink-700 ring-ink-200 hover:bg-ink-50")}
              >
                {option.label}
              </button>
            ))}
          </div>
        </Card>
      )}

      <div className="grid gap-6 xl:grid-cols-2">
        {groups.map((group) => (
          <Card key={group.id} className="space-y-1 p-4">
            <h2 className="mb-2 font-semibold">{group.label}</h2>
            <ul className="divide-y divide-ink-100">
              {group.providers.map((provider) => (
                <ProviderRow
                  key={provider.provider}
                  provider={provider}
                  now={now}
                  admin={admin}
                  presets={presets}
                  busy={set.isPending || clear.isPending}
                  onPreset={(fault) => set.mutate({ provider: provider.provider, fault })}
                  onClear={() => clear.mutate(provider.provider)}
                  customOpen={custom === provider.provider}
                  onCustom={() => setCustom(custom === provider.provider ? null : provider.provider)}
                  onCustomSubmit={(fault) => {
                    set.mutate({ provider: provider.provider, fault: { ...fault, durationSeconds: lasting === 0 ? null : lasting } });
                    setCustom(null);
                  }}
                />
              ))}
            </ul>
          </Card>
        ))}
        {groups.length === 0 && !chaos.isLoading && <Card className="text-sm text-ink-500">The mock providers did not answer.</Card>}
      </div>

      <div className="grid gap-6 xl:grid-cols-2">
        <Card className="space-y-3 p-4">
          <h2 className="font-semibold">Infrastructure</h2>
          {chaos.data && !chaos.data.containerControl ? (
            <p className="text-sm text-ink-500">The simulator cannot reach Docker here, so containers cannot be stopped (docker compose mounts the Docker socket into it).</p>
          ) : (
            <ul className="divide-y divide-ink-100">
              {(chaos.data?.containers ?? []).map((container) => {
                const up = container.state === "running";
                return (
                  <li key={container.name} className="flex items-center justify-between gap-3 py-2">
                    <div>
                      <p className="text-sm font-medium">{container.name.replace(/^walletpk-/, "")}</p>
                      <p className={cn("text-xs", up ? "text-ink-500" : "font-semibold text-red-700")}>{container.status ?? container.state}</p>
                    </div>
                    {admin &&
                      (up ? (
                        <Button size="sm" variant="outline" onClick={() => stopContainer.mutate(container.name)} loading={stopContainer.isPending && stopContainer.variables === container.name}>
                          <PowerOff className="h-4 w-4" aria-hidden /> Stop
                        </Button>
                      ) : (
                        <Button size="sm" onClick={() => startContainer.mutate(container.name)} loading={startContainer.isPending && startContainer.variables === container.name}>
                          <Power className="h-4 w-4" aria-hidden /> Start
                        </Button>
                      ))}
                  </li>
                );
              })}
            </ul>
          )}
          <p className="text-xs text-ink-500">Only containers on the simulator&apos;s allowed list appear: Kafka, Redis and the mock providers.</p>
        </Card>

        <Card className="space-y-3 p-4">
          <h2 className="font-semibold">What was done</h2>
          {(chaos.data?.events ?? []).length === 0 ? (
            <p className="text-sm text-ink-500">Nothing yet.</p>
          ) : (
            <ol className="space-y-1.5 text-sm">
              {[...(chaos.data?.events ?? [])].reverse().slice(0, 30).map((event, index) => (
                <li key={`${event.at}-${index}`} className="flex gap-3">
                  <span className="w-20 shrink-0 text-xs leading-5 text-ink-400">
                    <When at={event.at} />
                  </span>
                  <span>{event.text}</span>
                </li>
              ))}
            </ol>
          )}
        </Card>
      </div>
    </div>
  );
}

function ProviderRow(props: {
  provider: ProviderFaults;
  now: number;
  admin: boolean;
  presets: ReturnType<typeof faultPresets>;
  busy: boolean;
  onPreset: (fault: ProviderFault) => void;
  onClear: () => void;
  customOpen: boolean;
  onCustom: () => void;
  onCustomSubmit: (fault: ProviderFault) => void;
}) {
  const { provider, now, admin, presets } = props;
  const fault = provider.faults;
  const description = describeFault(fault?.settings);
  const left = fault?.expiresAt ? Math.max(Math.ceil((Date.parse(fault.expiresAt) - now) / 1000), 0) : null;
  return (
    <li className="py-2.5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="min-w-0">
          <p className="text-sm font-medium">
            {providerName(provider.provider)} <span className="text-xs font-normal text-ink-400">{provider.provider}</span>
          </p>
          <p className={cn("text-xs", description ? "font-semibold text-amber-700" : "text-ink-500")}>
            {description || "Healthy"}
            {description && left !== null && ` · lifts in ${left} s`}
          </p>
        </div>
        {admin && (
          <div className="flex flex-wrap items-center gap-1">
            {presets.map((preset) => (
              <button
                key={preset.id}
                type="button"
                title={preset.description}
                disabled={props.busy}
                onClick={() => props.onPreset(preset.fault)}
                className="rounded-lg border border-ink-200 bg-white px-2 py-1 text-xs font-medium text-ink-700 hover:border-amber-300 hover:bg-amber-50 disabled:opacity-50"
              >
                {preset.label}
              </button>
            ))}
            <button type="button" onClick={props.onCustom} className="rounded-lg p-1 text-ink-500 hover:bg-ink-100" aria-label={`Custom fault for ${providerName(provider.provider)}`} aria-expanded={props.customOpen}>
              <SlidersHorizontal className="h-4 w-4" aria-hidden />
            </button>
            {fault && (
              <button type="button" onClick={props.onClear} disabled={props.busy} className="rounded-lg p-1 text-ink-500 hover:bg-ink-100" aria-label={`Clear ${providerName(provider.provider)}'s faults`}>
                <X className="h-4 w-4" aria-hidden />
              </button>
            )}
          </div>
        )}
      </div>
      {props.customOpen && <CustomFault onSubmit={props.onCustomSubmit} />}
    </li>
  );
}

function CustomFault({ onSubmit }: { onSubmit: (fault: ProviderFault) => void }) {
  const [latency, setLatency] = useState("0");
  const [errors, setErrors] = useState("0");
  const [timeouts, setTimeouts] = useState("0");
  const [ghosts, setGhosts] = useState("0");
  const [only, setOnly] = useState<string[]>([]);
  const rate = (value: string) => Math.min(Math.max(Number(value) / 100, 0), 1) || null;
  return (
    <form
      className="mt-2 space-y-2 rounded-xl bg-ink-50 p-3"
      onSubmit={(event) => {
        event.preventDefault();
        onSubmit({
          latencyMs: Number(latency) || null,
          jitterMs: null,
          errorRate: rate(errors),
          timeoutRate: rate(timeouts),
          acceptButTimeoutRate: rate(ghosts),
          timeoutMs: rate(timeouts) || rate(ghosts) ? 10_000 : null,
          outage: null,
          outageMode: null,
          durationSeconds: null,
          operations: only.length > 0 ? only : null,
        });
      }}
    >
      <div className="grid grid-cols-2 gap-2 sm:grid-cols-4">
        <label className="text-xs font-medium">
          Extra latency (ms)
          <Input type="number" min={0} max={60_000} value={latency} onChange={(event) => setLatency(event.target.value)} className="mt-1 h-9" />
        </label>
        <label className="text-xs font-medium">
          Errors (%)
          <Input type="number" min={0} max={100} value={errors} onChange={(event) => setErrors(event.target.value)} className="mt-1 h-9" />
        </label>
        <label className="text-xs font-medium">
          Time out (%)
          <Input type="number" min={0} max={100} value={timeouts} onChange={(event) => setTimeouts(event.target.value)} className="mt-1 h-9" />
        </label>
        <label className="text-xs font-medium" title="The work is done but the answer never comes">
          Accept, then time out (%)
          <Input type="number" min={0} max={100} value={ghosts} onChange={(event) => setGhosts(event.target.value)} className="mt-1 h-9" />
        </label>
      </div>
      <div className="flex flex-wrap items-center gap-3 text-xs">
        <span className="font-medium">Only these calls:</span>
        {operations.map((operation) => (
          <label key={operation} className="flex items-center gap-1">
            <input
              type="checkbox"
              className="accent-brand-600"
              checked={only.includes(operation)}
              onChange={(event) => setOnly(event.target.checked ? [...only, operation] : only.filter((name) => name !== operation))}
            />
            {operation}
          </label>
        ))}
        <Button type="submit" size="sm" className="ml-auto h-8">
          Apply
        </Button>
      </div>
    </form>
  );
}
