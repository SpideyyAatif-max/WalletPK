import { api, downloadFile } from "./api";
import type { components } from "./api-types/simulation";

type Schemas = components["schemas"];

export type ActionSummary = Schemas["ActionSummary"];
export type BehaviourProfile = Schemas["BehaviourProfile"];
export type ChaosState = Schemas["ChaosState"];
export type Check = Schemas["Check"];
export type CityActivity = Schemas["CityActivity"];
export type CityFlow = Schemas["CityFlow"];
export type ContainerState = Schemas["ContainerState"];
export type EngineSnapshot = Schemas["EngineSnapshot"];
export type PoolSummary = Schemas["PoolSummary"];
export type ProviderFault = Schemas["ProviderFault"];
export type RunEvent = Schemas["RunEvent"];
export type ScenarioInfo = Schemas["ScenarioInfo"];
export type ScenarioParameter = Schemas["ScenarioParameter"];
export type ScenarioView = Schemas["ScenarioView"];
export type SimulationRun = Schemas["SimulationRun"];
export type TimelinePoint = Schemas["TimelinePoint"];
export type TrafficPlan = Schemas["TrafficPlan"];
export type TrafficRequest = Partial<Schemas["TrafficRequest"]>;

/** The faults one mock provider has in force (GET /api/simulation/chaos → providers, from the mock providers). */
export type ProviderFaults = {
  provider: string;
  faults: { provider: string; settings: Required<{ [K in keyof ProviderFault]: NonNullable<ProviderFault[K]> }>; setAt: string; expiresAt: string | null } | null;
};

/** sim.metrics as /hubs/ops pushes it ("Simulation"), every second while something runs. */
export type SimulationMetrics = {
  runId: string | null;
  scenario: string;
  state: string;
  stage: string | null;
  progress: number;
  targetTps: number;
  achievedTps: number;
  inFlight: number;
  users: number;
  succeeded: number;
  declined: number;
  failed: number;
  p95Ms: number;
  at: string;
  flows: CityFlow[] | null;
};

/** The Ledger's invariant report as a run keeps it (camelCase JSON). */
export type InvariantCheck = { name: string; description: string; passed: boolean; violations: number; detail: string };
export type InvariantReport = { checkedAt: string; healthy: boolean; durationMilliseconds: number; checks: InvariantCheck[] };

export const actionKinds = ["P2PTransfer", "BankTransfer", "BillPayment", "TopUp", "QrPayment", "CashIn", "CheckBalance"] as const;
export type ActionKind = (typeof actionKinds)[number];

export const actionNames: Record<string, string> = {
  P2PTransfer: "Wallet transfers",
  BankTransfer: "Bank transfers",
  BillPayment: "Bill payments",
  TopUp: "Mobile top-ups",
  QrPayment: "QR payments",
  CashIn: "Agent cash-ins",
  CheckBalance: "Balance checks",
};

export const profileNames: Record<string, string> = {
  student: "Students",
  salaried: "Salaried",
  shopkeeper: "Shopkeepers",
  agent: "Agents",
  fraudster: "Fraudsters",
};

const sim = "/api/simulation";

export const simulationApi = {
  profiles: () => api<BehaviourProfile[]>(`${sim}/profiles`),
  users: () => api<PoolSummary>(`${sim}/users`),
  grow: (count: number, mix?: Record<string, number>) => api<PoolSummary>(`${sim}/users`, { method: "POST", body: { count, mix: mix ?? null } }),
  cities: () => api<CityActivity[]>(`${sim}/cities`),

  traffic: () => api<EngineSnapshot>(`${sim}/traffic`),
  start: (request: TrafficRequest) => api<EngineSnapshot>(`${sim}/traffic/start`, { method: "POST", body: request }),
  change: (request: TrafficRequest) => api<EngineSnapshot>(`${sim}/traffic`, { method: "PUT", body: request }),
  pause: () => api<EngineSnapshot>(`${sim}/traffic/pause`, { method: "POST" }),
  resume: () => api<EngineSnapshot>(`${sim}/traffic/resume`, { method: "POST" }),
  stop: () => api<EngineSnapshot>(`${sim}/traffic/stop`, { method: "POST" }),

  chaos: () => api<ChaosState>(`${sim}/chaos`),
  setFault: (provider: string, fault: ProviderFault) => api<unknown>(`${sim}/chaos/providers/${encodeURIComponent(provider)}`, { method: "PUT", body: fault }),
  clearFault: (provider: string) => api<unknown>(`${sim}/chaos/providers/${encodeURIComponent(provider)}`, { method: "DELETE" }),
  stopContainer: (name: string) => api<unknown>(`${sim}/chaos/containers/${encodeURIComponent(name)}/stop`, { method: "POST" }),
  startContainer: (name: string) => api<unknown>(`${sim}/chaos/containers/${encodeURIComponent(name)}/start`, { method: "POST" }),
  calm: () => api<unknown>(`${sim}/chaos`, { method: "DELETE" }),

  scenarios: () => api<ScenarioView[]>(`${sim}/scenarios`),
  runScenario: (id: string, parameters: Record<string, number>) => api<SimulationRun>(`${sim}/scenarios/${id}/run`, { method: "POST", body: { parameters } }),
  runs: (limit = 50) => api<SimulationRun[]>(`${sim}/runs?limit=${limit}`),
  run: (id: string) => api<SimulationRun>(`${sim}/runs/${id}`),
  cancel: (id: string) => api<unknown>(`${sim}/runs/${id}/cancel`, { method: "POST" }),
  downloadReport: (run: Pick<SimulationRun, "id" | "scenario">) => downloadFile(`${sim}/runs/${run.id}/report.pdf`, `walletpk-${run.scenario.toLowerCase()}-report.pdf`),
};

export const simKeys = {
  profiles: ["sim", "profiles"] as const,
  users: ["sim", "users"] as const,
  cities: ["sim", "cities"] as const,
  traffic: ["sim", "traffic"] as const,
  chaos: ["sim", "chaos"] as const,
  scenarios: ["sim", "scenarios"] as const,
  runs: ["sim", "runs"] as const,
  run: (id: string) => ["sim", "run", id] as const,
};

// ---- Runs ----

export const runIsLive = (status: string | undefined): boolean => status === "Running";

/** How a run's status reads, and its colour. */
export function runTone(status: string): { label: string; tone: "good" | "bad" | "warn" | "neutral" | "live" } {
  switch (status) {
    case "Passed":
      return { label: "Passed", tone: "good" };
    case "Failed":
      return { label: "Failed", tone: "bad" };
    case "Error":
      return { label: "Could not finish", tone: "bad" };
    case "Cancelled":
      return { label: "Cancelled", tone: "warn" };
    case "Completed":
      return { label: "Completed", tone: "neutral" };
    case "Running":
      return { label: "Running", tone: "live" };
    default:
      return { label: status, tone: "neutral" };
  }
}

/** "1 min 05 s", "12.3 s". */
export function duration(fromIso: string, toIso: string | null | undefined, now: number): string {
  const ms = Math.max((toIso ? Date.parse(toIso) : now) - Date.parse(fromIso), 0);
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)} s`;
  const minutes = Math.floor(ms / 60_000);
  const seconds = Math.floor((ms % 60_000) / 1000);
  return `${minutes} min ${seconds.toString().padStart(2, "0")} s`;
}

/** "+1:05" since the run started, for its event list. */
export function offset(startIso: string, atIso: string): string {
  const seconds = Math.max(Math.floor((Date.parse(atIso) - Date.parse(startIso)) / 1000), 0);
  return `+${Math.floor(seconds / 60)}:${(seconds % 60).toString().padStart(2, "0")}`;
}

/** The invariant report a run kept, if it has one in the expected shape. */
export function invariantsOf(run: Pick<SimulationRun, "invariants">): InvariantReport | null {
  const value = run.invariants as Partial<InvariantReport> | null;
  return value && Array.isArray(value.checks) && typeof value.healthy === "boolean" ? (value as InvariantReport) : null;
}

// ---- Scenarios ----

/** A slider's step: whole numbers for counts, tenths for small fractional ranges. */
export function parameterStep(parameter: Pick<ScenarioParameter, "min" | "max" | "default">): number {
  const whole = [parameter.min, parameter.max, parameter.default].every(Number.isInteger);
  if (whole) return parameter.max - parameter.min > 2_000 ? 10 : 1;
  return parameter.max - parameter.min <= 5 ? 0.1 : 0.5;
}

/** Keeps a typed value inside the parameter's range. */
export function clampParameter(parameter: Pick<ScenarioParameter, "min" | "max">, value: number): number {
  if (!Number.isFinite(value)) return parameter.min;
  return Math.min(Math.max(value, parameter.min), parameter.max);
}

// ---- Chaos ----

export type FaultPreset = { id: string; label: string; description: string; fault: ProviderFault };

const noFault: ProviderFault = {
  latencyMs: null,
  jitterMs: null,
  errorRate: null,
  timeoutRate: null,
  acceptButTimeoutRate: null,
  outage: null,
  outageMode: null,
  timeoutMs: null,
  durationSeconds: null,
  operations: null,
};

/** One-tap faults for the chaos panel; each lifts by itself after `durationSeconds`. */
export function faultPresets(durationSeconds: number): FaultPreset[] {
  const lasting = { ...noFault, durationSeconds: durationSeconds > 0 ? durationSeconds : null };
  return [
    { id: "slow", label: "Slow", description: "Answers take 1.5 to 2.5 s", fault: { ...lasting, latencyMs: 1_500, jitterMs: 1_000 } },
    { id: "flaky", label: "Flaky", description: "One call in five fails (500)", fault: { ...lasting, errorRate: 0.2 } },
    { id: "timeouts", label: "Times out", description: "Payments hang 10 s, then 504; nothing is done", fault: { ...lasting, timeoutRate: 1, timeoutMs: 10_000, operations: ["pay"] } },
    {
      id: "ghost",
      label: "Accepts, then times out",
      description: "The money moves but the answer never comes: only the status query or settlement file tells",
      fault: { ...lasting, acceptButTimeoutRate: 0.5, timeoutMs: 10_000, operations: ["pay"] },
    },
    { id: "down", label: "Down", description: "Fully down: 503 at once", fault: { ...lasting, outage: true, outageMode: "Unavailable" } },
  ];
}

export type ProviderGroup = { id: string; label: string; providers: ProviderFaults[] };

const groupOrder: { id: string; label: string; match: (provider: string) => boolean }[] = [
  { id: "banks", label: "Raast and banks", match: (provider) => provider === "raast" || provider.startsWith("bank:") },
  { id: "billers", label: "Billers", match: (provider) => provider.startsWith("biller:") },
  { id: "telcos", label: "Mobile networks", match: (provider) => provider.startsWith("telco:") },
  { id: "other", label: "NADRA and messaging", match: () => true },
];

/** The mock providers grouped as the chaos panel shows them. */
export function providerGroups(state: Pick<ChaosState, "providers"> | undefined): ProviderGroup[] {
  const list = Array.isArray(state?.providers) ? (state.providers as ProviderFaults[]) : [];
  const groups = groupOrder.map((group) => ({ id: group.id, label: group.label, providers: [] as ProviderFaults[] }));
  for (const provider of list) {
    const index = groupOrder.findIndex((group) => group.match(provider.provider));
    groups[index]?.providers.push(provider);
  }

  return groups.filter((group) => group.providers.length > 0);
}

/** "HBL", "K-Electric", "Raast". */
export function providerName(provider: string): string {
  const names: Record<string, string> = {
    raast: "Raast",
    nadra: "NADRA",
    sms: "SMS gateway",
    email: "Email",
    "biller:KE": "K-Electric",
    "biller:LESCO": "LESCO",
    "biller:SNGPL": "SNGPL",
    "biller:PTCL": "PTCL",
    "bank:MEEZAN": "Meezan",
    "telco:JAZZ": "Jazz",
    "telco:ZONG": "Zong",
    "telco:TELENOR": "Telenor",
    "telco:UFONE": "Ufone",
  };
  return names[provider] ?? provider.split(":").pop() ?? provider;
}

/** A fault in force, in words: "slow +1500 ms, 20% errors, payments only". Empty when nothing is set. */
export function describeFault(settings: Partial<Record<keyof ProviderFault, unknown>> | null | undefined): string {
  if (!settings) return "";
  const parts: string[] = [];
  const percent = (value: unknown) => `${Math.round(Number(value) * 100)}%`;
  if (settings.outage) parts.push(settings.outageMode === "ConnectionReset" ? "down (connections dropped)" : "down");
  if (Number(settings.latencyMs) > 0) parts.push(`slow +${settings.latencyMs} ms${Number(settings.jitterMs) > 0 ? ` (±${settings.jitterMs})` : ""}`);
  if (Number(settings.errorRate) > 0) parts.push(`${percent(settings.errorRate)} errors`);
  if (Number(settings.timeoutRate) > 0) parts.push(`${percent(settings.timeoutRate)} time out`);
  if (Number(settings.acceptButTimeoutRate) > 0) parts.push(`${percent(settings.acceptButTimeoutRate)} accepted then time out`);
  const operations = Array.isArray(settings.operations) ? (settings.operations as string[]) : [];
  if (parts.length > 0 && operations.length > 0) parts.push(`${operations.join(", ")} calls only`);
  return parts.join(", ");
}

// ---- The money-flow map ----

export type FlowArc = CityFlow & { width: number; opacity: number };

/** The flows worth drawing (between two known cities), with a line width and opacity by amount. */
export function flowArcs(flows: CityFlow[] | null | undefined, known: (name: string) => boolean, maxWidth = 9): FlowArc[] {
  const shown = (flows ?? []).filter((flow) => known(flow.from) && known(flow.to) && flow.amountPaisa > 0);
  const largest = Math.max(...shown.map((flow) => flow.amountPaisa), 1);
  return shown.map((flow) => {
    const share = Math.sqrt(flow.amountPaisa / largest);
    return { ...flow, width: Math.max(1, share * maxWidth), opacity: 0.35 + share * 0.55 };
  });
}

/** Money moving within and out of each city in `flows`: what the city markers show. */
export function cityTotals(flows: CityFlow[] | null | undefined): Map<string, { out: number; in: number }> {
  const totals = new Map<string, { out: number; in: number }>();
  for (const flow of flows ?? []) {
    const from = totals.get(flow.from) ?? { out: 0, in: 0 };
    from.out += flow.amountPaisa;
    totals.set(flow.from, from);
    const to = totals.get(flow.to) ?? { out: 0, in: 0 };
    to.in += flow.amountPaisa;
    totals.set(flow.to, to);
  }

  return totals;
}

/** A curved path between two points, bowed to one side so A→B and B→A do not overlap. */
export function arcPath(from: { x: number; y: number }, to: { x: number; y: number }): string {
  if (from.x === to.x && from.y === to.y) {
    // Money within a city: a small loop above it.
    return `M ${from.x - 4} ${from.y - 2} C ${from.x - 14} ${from.y - 26}, ${from.x + 14} ${from.y - 26}, ${from.x + 4} ${from.y - 2}`;
  }

  const midX = (from.x + to.x) / 2;
  const midY = (from.y + to.y) / 2;
  const dx = to.x - from.x;
  const dy = to.y - from.y;
  const bow = 0.22;
  return `M ${round(from.x)} ${round(from.y)} Q ${round(midX - dy * bow)} ${round(midY + dx * bow)} ${round(to.x)} ${round(to.y)}`;
}

const round = (value: number) => Math.round(value * 10) / 10;

// ---- Live figures ----

export type LivePoint = { at: number; targetTps: number; achievedTps: number; p95Ms: number; failedPerSecond: number };

/**
 * Adds a second of sim.metrics to the rolling series the charts draw (the last `keep` seconds). A new run starts
 * a new series; failures are turned from a running total into a per-second count.
 */
export function addLivePoint(series: LivePoint[], previous: SimulationMetrics | null, metrics: SimulationMetrics, keep = 120): LivePoint[] {
  const sameRun = previous !== null && previous.runId === metrics.runId;
  const at = Date.parse(metrics.at);
  const latest = series.at(-1);
  if (sameRun && latest !== undefined && at <= latest.at) return series;
  const failedPerSecond = sameRun ? Math.max(metrics.failed - previous.failed, 0) : 0;
  const point = { at, targetTps: metrics.targetTps, achievedTps: metrics.achievedTps, p95Ms: metrics.p95Ms, failedPerSecond };
  return [...(sameRun ? series : []), point].slice(-keep);
}

/** The same series from the engine's snapshot, for when the live feed is not connected. */
export function seriesFromTimeline(timeline: TimelinePoint[], at: number): LivePoint[] {
  const last = timeline.at(-1)?.second ?? 0;
  return timeline.map((point) => ({
    at: at - (last - point.second) * 1000,
    targetTps: point.targetTps,
    achievedTps: point.succeeded + point.declined,
    p95Ms: point.p95Ms,
    failedPerSecond: point.failed,
  }));
}

/** "1,234" or "12.5" for rates. */
export function formatRate(value: number): string {
  return value >= 100 ? Math.round(value).toLocaleString("en-PK") : value.toFixed(1);
}

/** Rs. amounts on the map: "Rs. 1.2 lakh", "Rs. 3.4 crore", as Pakistanis count. */
export function compactRupees(paisa: number): string {
  const rupees = paisa / 100;
  if (rupees >= 10_000_000) return `Rs. ${(rupees / 10_000_000).toFixed(1)} crore`;
  if (rupees >= 100_000) return `Rs. ${(rupees / 100_000).toFixed(1)} lakh`;
  if (rupees >= 1_000) return `Rs. ${(rupees / 1_000).toFixed(1)}k`;
  return `Rs. ${Math.round(rupees).toLocaleString("en-PK")}`;
}
