import { describe, expect, it } from "vitest";
import { mapViewBox, project } from "./pakistan-map";
import {
  addLivePoint,
  arcPath,
  cityTotals,
  clampParameter,
  compactRupees,
  describeFault,
  duration,
  faultPresets,
  flowArcs,
  invariantsOf,
  offset,
  parameterStep,
  providerGroups,
  providerName,
  runTone,
  seriesFromTimeline,
  type SimulationMetrics,
} from "./simulation";

const metrics = (overrides: Partial<SimulationMetrics> = {}): SimulationMetrics => ({
  runId: "run-1",
  scenario: "S1",
  state: "Running",
  stage: null,
  progress: 10,
  targetTps: 50,
  achievedTps: 48,
  inFlight: 3,
  users: 100,
  succeeded: 1_000,
  declined: 10,
  failed: 4,
  p95Ms: 40,
  at: "2026-12-02T10:00:00Z",
  flows: [],
  ...overrides,
});

describe("the live series", () => {
  it("turns the running failure count into failures per second, and starts again for a new run", () => {
    const first = metrics();
    let series = addLivePoint([], null, first);
    expect(series).toHaveLength(1);
    expect(series[0]?.failedPerSecond).toBe(0);

    const second = metrics({ at: "2026-12-02T10:00:01Z", failed: 9 });
    series = addLivePoint(series, first, second);
    expect(series.map((point) => point.failedPerSecond)).toEqual([0, 5]);

    expect(addLivePoint(series, second, second), "the same second twice").toBe(series);
    expect(addLivePoint(series, second, metrics({ runId: "run-2", at: "2026-12-02T10:00:02Z" }))).toHaveLength(1);
  });

  it("keeps only the last seconds", () => {
    let series: ReturnType<typeof addLivePoint> = [];
    let previous: SimulationMetrics | null = null;
    for (let second = 0; second < 10; second++) {
      const next = metrics({ at: new Date(Date.UTC(2026, 11, 2, 10, 0, second)).toISOString() });
      series = addLivePoint(series, previous, next, 4);
      previous = next;
    }

    expect(series).toHaveLength(4);
  });

  it("can be rebuilt from the engine's timeline", () => {
    const series = seriesFromTimeline(
      [
        { second: 1, targetTps: 10, started: 10, succeeded: 8, declined: 1, failed: 1, p95Ms: 20 },
        { second: 2, targetTps: 10, started: 10, succeeded: 10, declined: 0, failed: 0, p95Ms: 25 },
      ],
      10_000,
    );
    expect(series).toEqual([
      { at: 9_000, targetTps: 10, achievedTps: 9, p95Ms: 20, failedPerSecond: 1 },
      { at: 10_000, targetTps: 10, achievedTps: 10, p95Ms: 25, failedPerSecond: 0 },
    ]);
  });
});

describe("the money-flow map", () => {
  it("draws only flows between known cities, wider for more money", () => {
    const arcs = flowArcs(
      [
        { from: "Karachi", to: "Lahore", count: 10, amountPaisa: 1_000_000 },
        { from: "Lahore", to: "Karachi", count: 1, amountPaisa: 10_000 },
        { from: "Karachi", to: "Atlantis", count: 1, amountPaisa: 500_000 },
      ],
      (name) => name !== "Atlantis",
    );
    expect(arcs.map((arc) => arc.to)).toEqual(["Lahore", "Karachi"]);
    const [wide, narrow] = arcs;
    expect(wide?.width).toBe(9);
    expect(narrow?.width).toBeLessThan(9);
    expect(narrow?.width).toBeGreaterThanOrEqual(1);
  });

  it("sums what leaves and reaches each city", () => {
    const totals = cityTotals([
      { from: "Karachi", to: "Lahore", count: 2, amountPaisa: 300 },
      { from: "Lahore", to: "Karachi", count: 1, amountPaisa: 100 },
      { from: "Karachi", to: "Karachi", count: 1, amountPaisa: 50 },
    ]);
    expect(totals.get("Karachi")).toEqual({ out: 350, in: 150 });
    expect(totals.get("Lahore")).toEqual({ out: 100, in: 300 });
  });

  it("bows A→B and B→A to opposite sides, and loops money within a city", () => {
    const karachi = { x: 100, y: 400 };
    const lahore = { x: 400, y: 150 };
    expect(arcPath(karachi, lahore)).not.toBe(arcPath(lahore, karachi).split(" ").reverse().join(" "));
    expect(arcPath(karachi, lahore)).toMatch(/^M 100 400 Q /);
    expect(arcPath(karachi, karachi)).toMatch(/^M 96 398 C /);
  });

  it("puts the cities where they are", () => {
    const karachi = project(24.8607, 67.0011);
    const lahore = project(31.5204, 74.3587);
    const peshawar = project(34.0151, 71.5249);
    for (const city of [karachi, lahore, peshawar]) {
      expect(city.x).toBeGreaterThan(0);
      expect(city.x).toBeLessThan(mapViewBox.width);
      expect(city.y).toBeGreaterThan(0);
      expect(city.y).toBeLessThan(mapViewBox.height);
    }

    expect(karachi.y).toBeGreaterThan(lahore.y);
    expect(lahore.x).toBeGreaterThan(karachi.x);
    expect(peshawar.y).toBeLessThan(lahore.y);
  });

  it("counts rupees the Pakistani way", () => {
    expect(compactRupees(50_000)).toBe("Rs. 500");
    expect(compactRupees(250_000)).toBe("Rs. 2.5k");
    expect(compactRupees(12_500_000)).toBe("Rs. 1.3 lakh");
    expect(compactRupees(3_400_000_000)).toBe("Rs. 3.4 crore");
  });
});

describe("chaos", () => {
  it("groups the providers as the panel shows them", () => {
    const groups = providerGroups({
      providers: [
        { provider: "raast", faults: null },
        { provider: "bank:HBL", faults: null },
        { provider: "biller:KE", faults: null },
        { provider: "telco:JAZZ", faults: null },
        { provider: "nadra", faults: null },
        { provider: "sms", faults: null },
      ],
    });
    expect(groups.map((group) => [group.id, group.providers.map((provider) => provider.provider)])).toEqual([
      ["banks", ["raast", "bank:HBL"]],
      ["billers", ["biller:KE"]],
      ["telcos", ["telco:JAZZ"]],
      ["other", ["nadra", "sms"]],
    ]);
    expect(providerGroups(undefined)).toEqual([]);
    expect(providerGroups({ providers: null })).toEqual([]);
  });

  it("names providers as people know them", () => {
    expect(providerName("biller:KE")).toBe("K-Electric");
    expect(providerName("bank:HBL")).toBe("HBL");
    expect(providerName("telco:UFONE")).toBe("Ufone");
  });

  it("describes a fault in words", () => {
    expect(describeFault(null)).toBe("");
    expect(describeFault({ latencyMs: 0, errorRate: 0, outage: false })).toBe("");
    expect(describeFault({ latencyMs: 1500, jitterMs: 1000, errorRate: 0.2, operations: ["pay"] })).toBe("slow +1500 ms (±1000), 20% errors, pay calls only");
    expect(describeFault({ outage: true, outageMode: "ConnectionReset" })).toBe("down (connections dropped)");
    expect(describeFault({ acceptButTimeoutRate: 0.5, timeoutRate: 1 })).toBe("100% time out, 50% accepted then time out");
  });

  it("gives every preset the chosen duration, or none to last until cleared", () => {
    expect(faultPresets(60).every((preset) => preset.fault.durationSeconds === 60)).toBe(true);
    expect(faultPresets(0).every((preset) => preset.fault.durationSeconds === null)).toBe(true);
    expect(faultPresets(60).find((preset) => preset.id === "down")?.fault.outage).toBe(true);
  });
});

describe("runs and scenarios", () => {
  it("reads a run's status", () => {
    expect(runTone("Passed")).toEqual({ label: "Passed", tone: "good" });
    expect(runTone("Error").label).toBe("Could not finish");
    expect(runTone("Running").tone).toBe("live");
  });

  it("says how long it took and when each event happened", () => {
    expect(duration("2026-12-02T10:00:00Z", "2026-12-02T10:00:12.300Z", 0)).toBe("12.3 s");
    expect(duration("2026-12-02T10:00:00Z", "2026-12-02T10:01:05Z", 0)).toBe("1 min 05 s");
    expect(duration("2026-12-02T10:00:00Z", null, Date.parse("2026-12-02T10:00:30Z"))).toBe("30.0 s");
    expect(offset("2026-12-02T10:00:00Z", "2026-12-02T10:02:07Z")).toBe("+2:07");
  });

  it("only trusts an invariant report of the right shape", () => {
    expect(invariantsOf({ invariants: null })).toBeNull();
    expect(invariantsOf({ invariants: { something: 1 } })).toBeNull();
    const report = { checkedAt: "2026-12-02T10:00:00Z", healthy: true, durationMilliseconds: 12, checks: [] };
    expect(invariantsOf({ invariants: report })).toBe(report);
  });

  it("steps and clamps scenario parameters", () => {
    expect(parameterStep({ min: 1, max: 200, default: 20 })).toBe(1);
    expect(parameterStep({ min: 10, max: 10_000, default: 500 })).toBe(10);
    expect(parameterStep({ min: 0.5, max: 60, default: 2 })).toBe(0.5);
    expect(parameterStep({ min: 0, max: 1, default: 0.1 })).toBe(0.1);
    expect(clampParameter({ min: 1, max: 10 }, 50)).toBe(10);
    expect(clampParameter({ min: 1, max: 10 }, Number.NaN)).toBe(1);
  });
});
